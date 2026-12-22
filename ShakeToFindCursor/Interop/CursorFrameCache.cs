using System.Drawing;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ShakeToFindCursor;

public static partial class CursorHelper
{
    private const uint Arrow = 32512;
    // Charge color plus mask conservatively. The handle limit also bounds many
    // tiny entries, whose USER/GDI overhead is not proportional to pixel area.
    internal const long FrameBudget = 16 * 1024 * 1024;
    internal const int FrameLimit = 128;
    private readonly record struct FrameKey(uint Role, uint Dpi, double Scale);
    private sealed record Entry(FrameKey Key, IntPtr Handle, long Bytes)
    {
        public CursorSignature? Signature;
    }
    private static readonly LinkedList<Entry> _recent = new();
    private static readonly Dictionary<FrameKey, LinkedListNode<Entry>> _frames = new();
    private static readonly Dictionary<uint, FrameKey> _installed = new();
    private static readonly Dictionary<IntPtr, uint> _sharedRoles = new();
    private static long _frameBytes;
    internal static (int Count, long Bytes, long Installs) Usage
    {
        get { lock (_sync) return (_frames.Count, _frameBytes, _installCount); }
    }
    private static long _installCount;

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo { public int Size, Flags; public IntPtr Handle; public MouseHook.NativePoint Point; }
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);

    private static FrameKey SelectFrame(uint id, double scale, uint dpi)
    {
        double frame = CachedDpi == dpi && _frameScales.Length > 0
            ? _frameScales[FrameIndex(scale)] : Math.Round(Math.Clamp(scale, 1, 10), 2);
        if (id == Arrow && _sources[id].Artwork?.IsArrow == true && scale <= VectorCursorArtwork.ArrowTail)
        {
            const double start = VectorCursorArtwork.ArrowRest, end = VectorCursorArtwork.ArrowTail;
            int step = (int)Math.Round(64 * Math.Clamp((scale - start) / (end - start), 0, 1));
            frame = step == 0 ? 1 : start + (end - start) * step / 64;
        }
        return new(id, dpi, frame);
    }

    // All access is under _sync. A borrowed handle must be copied before
    // SetSystemCursor takes ownership; an oversize one passes straight through.
    private static IntPtr GetFrame(FrameKey key, Size size, out bool borrowed)
    {
        borrowed = true;
        var source = _sources[key.Role];
        // CopyIcon flattens ANI handles. Give Windows a fresh, unshared
        // animation at rest, including when returning to the original DPI.
        if (key.Scale == 1 && IsAnimated(source))
        {
            borrowed = false;
            return CreateBaseFrame(source, size);
        }
        if (key.Scale == 1 && source.Size == size) return source.Handle;
        if (_frames.TryGetValue(key, out var hit))
        {
            _recent.Remove(hit);
            _recent.AddFirst(hit);
            return hit.Value.Handle;
        }

        long width = Math.Max(1, (long)Math.Round(size.Width * key.Scale));
        long height = Math.Max(1, (long)Math.Round(size.Height * key.Scale));
        int signatureBytes = Unsafe.SizeOf<CursorSignature?>();
        long bytes = width * height * 5 + signatureBytes;
        var handle = CreateFrame(source, key.Scale, size);
        if (handle == IntPtr.Zero || bytes > FrameBudget)
        {
            borrowed = false;
            return handle;
        }
        while (_frames.Count >= FrameLimit || _frameBytes + bytes > FrameBudget)
        {
            // Retain small arrow frames (particularly the finely stepped native
            // handoff) ahead of large or infrequently visible roles.
            var oldest = _recent.Last;
            while (oldest != null && oldest.Value.Key.Role == Arrow && oldest.Value.Key.Scale <= 2
                && oldest.Value.Bytes <= 128 * 128 * 5 + signatureBytes)
                oldest = oldest.Previous;
            oldest ??= _recent.Last!;
            _recent.Remove(oldest);
            _frames.Remove(oldest.Value.Key);
            DestroyIcon(oldest.Value.Handle);
            _frameBytes -= oldest.Value.Bytes;
        }
        _frames.Add(key, _recent.AddFirst(new Entry(key, handle, bytes)));
        _frameBytes += bytes;
        return handle;
    }

    private static void ClearFrameCache()
    {
        foreach (var entry in _recent) DestroyIcon(entry.Handle);
        _frames.Clear();
        _recent.Clear();
        _frameBytes = 0;
        _installed.Clear();
    }

    private static void Install(FrameKey key)
    {
        if (_installed.TryGetValue(key.Role, out var previous))
        {
            if (previous == key) return;
            if (!StillInstalled(previous))
            {
                // Another program owns this role. Wait for it to give back the
                // native image before trying to enlarge this cursor again.
                _installed[key.Role] = new FrameKey(key.Role, _sourceDpi, 1);
                return;
            }
        }
        var size = ScaleNativeSize(_sources[key.Role].Size, _sourceDpi, key.Dpi);
        var handle = GetFrame(key, size, out bool borrowed);
        if (handle == IntPtr.Zero) return;
        var owned = borrowed ? CopyIcon(handle) : handle;
        if (owned == IntPtr.Zero) return;
        if (!SetSystemCursor(owned, key.Role)) { DestroyIcon(owned); return; }
        _installed[key.Role] = key;
        _installCount++;
    }

    [DllImport("gdi32.dll")]
    private static extern int GetBitmapBits(IntPtr bitmap, int count, [Out] byte[] bits);

    // Only the immutable reference is cached. The shared cursor may change in
    // place without a notification, even when its size and hotspot stay the same.
    private readonly record struct Plane(int Width, int Height, int Stride, UInt128 Pixels);
    private readonly record struct CursorSignature(int X, int Y, Plane Mask, Plane Color);
    private static readonly byte[] PlaneBuffer = new byte[256 * 1024]; // serialized by _sync

    private static bool StillInstalled(FrameKey previous)
    {
        var source = _sources[previous.Role];
        if (previous.Scale == 1 && IsAnimated(source)) return true;
        CursorSignature? expected;
        if (previous.Scale == 1 && previous.Dpi == _sourceDpi) expected = ReadCursor(source.Handle);
        else if (_frames.TryGetValue(previous, out var frame))
            expected = frame.Value.Signature ??= ReadCursor(frame.Value.Handle);
        else return true; // uncached oversized frame, or evicted since installation

        return expected.HasValue && ReadCursor(LoadCursor(0, (int)previous.Role)) == expected;
    }

    private static CursorSignature? ReadCursor(IntPtr handle)
    {
        if (!GetIconInfo(handle, out var info)) return null;
        try
        {
            if (ReadPlane(info.hbmMask) is not { } mask || ReadPlane(info.hbmColor) is not { } color)
                return null;
            return new(info.xHotspot, info.yHotspot, mask, color);
        }
        finally { DeleteObject(info.hbmColor); DeleteObject(info.hbmMask); }
    }

    private static Plane? ReadPlane(IntPtr bitmap)
    {
        if (bitmap == 0) return default(Plane); // monochrome cursors have no color plane
        if (GetObject(bitmap, Marshal.SizeOf<BITMAP>(), out var data) == 0) return null;
        int bytes = (int)Math.Min((long)data.Height * data.WidthBytes, PlaneBuffer.Length);
        if (bytes <= 0 || GetBitmapBits(bitmap, bytes, PlaneBuffer) != bytes) return null;
        return new(data.Width, data.Height, data.WidthBytes, XxHash128.HashToUInt128(PlaneBuffer.AsSpan(0, bytes)));
    }

    public static void ApplyScale(double scale)
    {
        lock (_sync)
        {
            if (_frameScales.Length != 0) ApplyScaleForDpi(scale, CachedDpi);
        }
    }

    internal static void ApplyScaleForDpi(double scale, uint pointerDpi)
    {
        lock (_sync)
        {
            if (_disposed || _sourcesDirty || _sources.Count == 0) return;
            var arrow = SelectFrame(Arrow, scale, pointerDpi);
            var previous = _installed.GetValueOrDefault(Arrow);
            var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
            uint role = scale > 1 && GetCursorInfo(ref info) ? _sharedRoles.GetValueOrDefault(info.Handle) : 0;
            // Several shrink steps map to the same 1x arrow. Skip duplicate
            // work, but always check the final restore and any other active role.
            if (scale > 1 && role is 0 or Arrow && previous == arrow && _requestedDpi == pointerDpi) return;

            // Direct registry changes need not raise UserPreferenceChanged.
            // Check before leaving or returning to the native frame, including
            // the early 1x arrow during shrink and idle monitor changes.
            bool checkTheme = scale <= 1 || previous.Dpi != pointerDpi || previous.Scale == 1 || arrow.Scale == 1;
            if (checkTheme && ReadThemeSignature(includeFiles: false) != _sourceSettings)
            {
                _ = RefreshFramesAsync(_requestedFactor, pointerDpi, refreshSources: true);
                return;
            }
            if (_requestedDpi != pointerDpi)
                _ = RefreshFramesAsync(_requestedFactor, pointerDpi);
            if (scale <= 1)
            {
                // Repair every touched role and any new monitor baseline. Unchanged
                // roles are skipped, so native animated cursors keep their phase.
                foreach (uint id in SYSTEM_CURSORS) Install(new FrameKey(id, pointerDpi, 1));
                return;
            }
            // Keep the ordinary arrow ready as the fallback when leaving controls.
            // Private application cursors have no system role to replace.
            Install(arrow);
            if (role is not (0 or Arrow))
                Install(SelectFrame(role, scale, pointerDpi));
        }
    }

    private static async Task RefreshFramesAsync(double factor, uint dpi, bool refreshSources = false)
    {
        try { await RequestCaches(factor, dpi, refreshSources).ConfigureAwait(false); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError("Cursor cache refresh failed: {0}", ex); }
    }
}
