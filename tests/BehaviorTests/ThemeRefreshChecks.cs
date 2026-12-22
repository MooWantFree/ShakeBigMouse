using Microsoft.Win32;
using ShakeToFindCursor;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;

internal static partial class Program
{
    [DllImport("advapi32.dll")]
    private static extern int RegOverridePredefKey(nint key, nint replacement);

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfoW(uint action, uint param, nint data, uint flags);

    // Opt-in desktop test. Hide the scheme from this process only. No user
    // registry values are modified, and the real scheme is reloaded on exit.
    private static void VerifyThemeRefresh()
    {
        using var alternateRoot = Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse")
            ?? throw new Exception("Missing mouse preferences.");
        void HideScheme(bool hide)
        {
            int error = RegOverridePredefKey((nint)(int)RegistryHive.CurrentUser,
                hide ? alternateRoot.Handle.DangerousGetHandle() : 0);
            if (error != 0) throw new System.ComponentModel.Win32Exception(error);
        }

        uint dpi = MonitorDpi.SystemDpi;
        CursorHelper.RestoreThemeCursors();
        var original = ArrowPixels();
        var nativeSize = CursorHelper.GetCursorSize(CursorHelper.LoadCursor(0, 32512));
        try
        {
            foreach (bool repairDuringShake in new[] { false, true })
            {
                HideScheme(true);
                try
                {
                    if (CursorHelper.GetThemeSignature() != "")
                        throw new Exception("Test scheme isolation failed.");
                    // Use a visibly different native cursor as the cached fallback.
                    var fallback = CursorHelper.CopyIcon(CursorHelper.LoadCursor(0, 32515));
                    if (fallback == 0 || !CursorHelper.SetSystemCursor(fallback, 32512))
                        throw new Exception("Could not install temporary cursor.");
                    CursorHelper.RequestCaches(2, dpi, refreshSources: true).GetAwaiter().GetResult();
                    if (CursorDescription(CursorHelper.LoadCursor(0, 32512)) !=
                        CursorDescription(CursorHelper.LoadCursor(0, 32515)))
                        throw new Exception("A missing scheme caused a destructive theme reload.");
                    if (repairDuringShake) CursorHelper.ApplyScaleForDpi(2, dpi);
                }
                finally { HideScheme(false); }

                // An external repair can reload Windows without notifying the app.
                if (!SystemParametersInfoW(0x57, 0, 0, 0) || ArrowPixels() != original)
                    throw new Exception("External restore failed.");
                long before = CursorHelper.CacheGeneration;
                long installs = CursorHelper.Usage.Installs;
                CursorHelper.ApplyScaleForDpi(repairDuringShake ? 1 : 2, dpi);
                CursorHelper.RequestCaches(2, dpi).GetAwaiter().GetResult();
                if (CursorHelper.CacheGeneration != before + 1 || CursorHelper.Usage.Installs != installs)
                    throw new Exception("The renderer used stale handles after the scheme changed.");
                CursorHelper.ApplyScaleForDpi(2, dpi);
                if (CursorHelper.GetCursorSize(CursorHelper.LoadCursor(0, 32512)).Width != 2 * nativeSize.Width)
                    throw new Exception("The repaired scheme did not enlarge.");
                CursorHelper.ApplyScaleForDpi(1, dpi);
                if (ArrowPixels() != original || CursorHelper.CacheGeneration != before + 1)
                    throw new Exception("Normal shrink changed the original artwork or rebuilt the cache.");
            }

            // If settings disappear during a shake, undo the enlargement
            // from our own original. A new shake must then recover on its own.
            CursorHelper.ApplyScaleForDpi(2, dpi);
            HideScheme(true);
            try
            {
                CursorHelper.ApplyScaleForDpi(1, dpi);
                CursorHelper.RequestCaches(2, dpi).GetAwaiter().GetResult();
                if (ArrowPixels() != original) throw new Exception("Lost the baseline when the scheme disappeared.");
            }
            finally { HideScheme(false); }

            long generation = CursorHelper.CacheGeneration;
            var settings = new AppSettings { MagnificationFactor = 2, CommandLineDurationSeconds = .5 };
            var detector = new ShakeDetector(settings);
            using var animator = new CursorAnimator(detector, settings, new SystemCursorRenderer(() => dpi));
            var preview = animator.PreviewAsync(settings);
            WaitUntil(() => CursorHelper.GetCursorSize(CursorHelper.LoadCursor(0, 32512)).Width == 2 * nativeSize.Width);
            // Near rest the arrow is still shrinking on a native-sized canvas.
            if (!preview.Wait(5000) || CursorHelper.CacheGeneration != generation + 1 || ArrowPixels() != original)
                throw new Exception("The animator did not resume with the repaired cursor.");
            animator.Dispose();
            VerifyAnimatedRestore(dpi);
            VerifyExternalCursor(dpi);
        }
        finally
        {
            CursorHelper.Shutdown();
            CursorHelper.RestoreThemeCursors();
        }
    }

    private static void VerifyExternalCursor(uint dpi)
    {
        var native = ArrowPixels();
        var baseline = CursorDescription(CursorHelper.LoadCursor(0, 32512));
        foreach (var (duringShake, matchEnlarged) in new[] { (false, false), (true, false), (true, true) })
        {
            if (duringShake) CursorHelper.ApplyScaleForDpi(2, dpi);
            // The last pass reuses a warm 2x frame. Only the artwork changes.
            var target = matchEnlarged ? CursorDescription(CursorHelper.LoadCursor(0, 32512)) : baseline;
            if (matchEnlarged && target.Size != baseline.Size * 2) throw new Exception("Missing warm enlarged frame.");
            using var image = new Bitmap(target.Size.Width, target.Size.Height);
            using (var g = Graphics.FromImage(image)) g.FillEllipse(Brushes.Red, 0, 0, 20, 20);
            nint foreign = CursorHelper.CursorFromBitmap(image, target.HotX, target.HotY);
            if (!CursorHelper.SetSystemCursor(foreign, 32512)) throw new Exception("External install failed.");
            var replacement = ArrowPixels();
            CursorHelper.ApplyScaleForDpi(1.5, dpi);
            if (ArrowPixels() != replacement) throw new Exception("Overwrote another program's cursor mid-animation.");
            CursorHelper.ApplyScaleForDpi(1, dpi);
            CursorHelper.RestoreOwnedCursors();
            if (ArrowPixels() != replacement) throw new Exception("Overwrote another program's cursor.");
            if (!SystemParametersInfoW(0x57, 0, 0, 0)) throw new Exception("Could not restore external cursor.");
            CursorHelper.ApplyScaleForDpi(2, dpi);
            if (CursorHelper.GetCursorSize(CursorHelper.LoadCursor(0, 32512)) != baseline.Size * 2)
                throw new Exception("Failed to resume after the external cursor was released.");
            CursorHelper.ApplyScaleForDpi(1, dpi);
            if (ArrowPixels() != native) throw new Exception("Unexpected baseline after external cursor release.");
        }
        Console.WriteLine("  External replacements survived both idle and active animation, then released normally.");
    }

    private static void VerifyCursorVariants()
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Cursors");
        foreach (string name in new[] { "arrow_il.cur", "arrow_rl.cur", "aero_arrow_xl.cur" })
        {
            string path = Path.Combine(folder, name);
            nint cursor = CursorHelper.LoadImage(0, path, 2, 192, 192, 0x10);
            try
            {
                var size = CursorHelper.GetCursorSize(cursor, out bool mono);
                var original = CursorDescription(cursor);
                var source = new CursorHelper.CursorSource(path, cursor, size, null, mono);
                foreach (int scale in new[] { 2, 1 })
                {
                    nint frame = CursorHelper.CreateFrame(source, scale, size);
                    try
                    {
                        var actual = CursorDescription(frame);
                        CursorHelper.GetCursorSize(frame, out bool resultMono);
                        if (actual.Size != size * scale || mono != resultMono ||
                            Math.Abs(actual.HotX - original.HotX * scale) > 1 ||
                            Math.Abs(actual.HotY - original.HotY * scale) > 1)
                            throw new Exception($"{name}: {original} at {scale}x became {actual}, monochrome {mono} -> {resultMono}");
                    }
                    finally { CursorHelper.DestroyIcon(frame); }
                }
            }
            finally { CursorHelper.DestroyIcon(cursor); }
        }

        // A custom left-handed arrow has its tip on the right edge.
        using var image = new Bitmap(64, 64);
        using (var graphics = Graphics.FromImage(image))
            graphics.FillPolygon(Brushes.Black, new Point[] { new(61, 2), new(61, 45), new(32, 32) });
        nint mirrored = CursorHelper.CursorFromBitmap(image, 61, 2);
        try
        {
            var source = new CursorHelper.CursorSource(null, mirrored, image.Size, null, false);
            foreach (int side in new[] { 128, 48, 64 })
            {
                nint frame = CursorHelper.CreateFrame(source, side == 128 ? 2 : 1,
                    side == 48 ? new Size(48, 48) : image.Size);
                try
                {
                    var actual = CursorDescription(frame);
                    using var painted = PaintCursor(frame, side, Color.White);
                    if (Math.Abs(actual.HotX - 61 * side / 64.0) > 1 || Math.Abs(actual.HotY - 2 * side / 64.0) > 1 ||
                        painted.GetPixel(side * 7 / 8, side / 3).R > 80 || painted.GetPixel(side / 8, side / 3).R < 200)
                        throw new Exception($"Mirrored cursor or hotspot changed at {side}px: {actual}");
                }
                finally { CursorHelper.DestroyIcon(frame); }
            }
        }
        finally { CursorHelper.DestroyIcon(mirrored); }
    }

    private static void VerifyAnimatedRestore(uint dpi)
    {
        bool HasAnimation()
        {
            nint wait = CursorHelper.LoadCursor(0, 32514);
            int side = CursorHelper.GetCursorSize(wait).Width;
            using var first = PaintCursor(wait, side, Color.White, 0);
            using var second = PaintCursor(wait, side, Color.White, 1);
            for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
                if (first.GetPixel(x, y) != second.GetPixel(x, y)) return true;
            return false;
        }

        using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors");
        if (key?.GetValue("Wait") is not string path || !path.EndsWith(".ani", StringComparison.OrdinalIgnoreCase)
            || !HasAnimation()) return;
        foreach (var target in new[] { dpi == 96 ? 144u : 96u, dpi })
        {
            CursorHelper.RequestCaches(2, target).GetAwaiter().GetResult();
            CursorHelper.ApplyScaleForDpi(1, target);
            if (!HasAnimation()) throw new Exception($"The busy animation was flattened at {target} DPI.");
        }
        Console.WriteLine("  Native busy cursor retained distinct animation frames after both DPI changes.");
    }
}
