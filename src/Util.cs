using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace WinSnipper;

public static class Util
{
    public static string SnipsDir => Settings.Current.SaveDir;

    /// <summary>Recordings live in their own subfolder of the save dir.</summary>
    public static string RecordingsDir => Path.Combine(Settings.Current.SaveDir, "Recordings");

    /// <summary>"0.6.1" — assembly version without the trailing .0.</summary>
    public static string AppVersion
    {
        get
        {
            var v = typeof(Util).Assembly.GetName().Version ?? new Version(0, 0, 0);
            return $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public static string FormatHotkey(bool win, bool ctrl, bool alt, bool shift, uint vk)
    {
        var parts = new List<string>(5);
        if (win) parts.Add("Win");
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        parts.Add(System.Windows.Input.KeyInterop.KeyFromVirtualKey((int)vk).ToString());
        return string.Join(" + ", parts);
    }

    public static string CurrentHotkeyDisplay
    {
        get
        {
            var s = Settings.Current;
            return FormatHotkey(s.ModWin, s.ModCtrl, s.ModAlt, s.ModShift, s.HotkeyVk);
        }
    }

    public static string RecordHotkeyDisplay
    {
        get
        {
            var s = Settings.Current;
            return FormatHotkey(s.RecModWin, s.RecModCtrl, s.RecModAlt, s.RecModShift, s.RecHotkeyVk);
        }
    }

    public static void SavePng(BitmapSource image, string path, bool overwrite = true)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        ReliableIO.Write(path, encoder.Save, overwrite);
    }

    /// <summary>
    /// Writes a new capture without replacing any existing file. If the name
    /// is taken on disk, uses the next "name (n).png". Returns the path written.
    /// </summary>
    public static string SaveNewPng(BitmapSource image, string path)
    {
        string directory = Path.GetDirectoryName(path)!;
        string baseName = Path.GetFileNameWithoutExtension(path);
        int next = 2;
        var numbered = System.Text.RegularExpressions.Regex.Match(baseName, @"^(.*) \((\d+)\)$");
        if (numbered.Success)
        {
            baseName = numbered.Groups[1].Value;
            next = int.Parse(numbered.Groups[2].Value) + 1;
        }
        string candidate = path;
        for (int attempt = 0; ; attempt++, next++)
        {
            if (!File.Exists(candidate))
            {
                try { SavePng(image, candidate, overwrite: false); return candidate; }
                catch (IOException) when (File.Exists(candidate) && attempt < 1000) { }
            }
            candidate = Path.Combine(directory, $"{baseName} ({next}).png");
        }
    }

    /// <summary>Clipboard occasionally throws CLIPBRD_E_CANT_OPEN when another app holds it; retry briefly.</summary>
    private static long _clipboardRevision;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    private static Task<bool> WriteClipboardAsync(Action write, Func<uint>? sequenceReader = null)
    {
        long revision = Interlocked.Increment(ref _clipboardRevision);
        var readSequence = sequenceReader ?? GetClipboardSequenceNumber;
        return WriteClipboardCoreAsync(write, readSequence, revision, readSequence());
    }

    // The write is abandoned once a newer request of ours, or anybody else's
    // copy, has replaced what the clipboard held when the request was made.
    private static Task<bool> WriteClipboardCoreAsync(Action write, Func<uint> readSequence, long revision, uint sequence) =>
        ReliableIO.RetryAsync(() => { using (UiWatchdog.Enter("clipboard")) write(); },
            mayContinue: () => revision == Interlocked.Read(ref _clipboardRevision) && sequence == readSequence());

    /// <summary>
    /// Copies an image. The pixels are prepared on a worker for anything but a
    /// small snip, so a full-desktop selection never holds the UI thread; the
    /// request keeps its place in line, so a later copy is never overwritten
    /// by an earlier, larger one that took longer to prepare.
    /// </summary>
    public static async Task<bool> SetClipboardAsync(BitmapSource image)
    {
        long revision = Interlocked.Increment(ref _clipboardRevision);
        uint sequence = GetClipboardSequenceNumber();
        IntPtr dib;
        try
        {
            bool large = (long)image.PixelWidth * image.PixelHeight > ClipboardImage.InlinePixels;
            dib = large && image.IsFrozen
                ? await Task.Run(() => ClipboardImage.BuildDib(image))
                : ClipboardImage.BuildDib(image);
        }
        catch (Exception ex)
        {
            LogCrash("ClipboardImage", ex);
            return false;
        }
        bool placed = false;
        try { return placed = await WriteClipboardCoreAsync(() => ClipboardImage.Place(dib), GetClipboardSequenceNumber, revision, sequence); }
        finally { if (!placed) ClipboardImage.Free(dib); }
    }

    public static Task<bool> SetClipboardFileAsync(string path) =>
        WriteClipboardAsync(() => Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { path }));

    public static Task<bool> SetClipboardTextAsync(string text) =>
        WriteClipboardAsync(() => Clipboard.SetText(text));

    public static bool TrySetClipboard(BitmapSource image)
    {
        Interlocked.Increment(ref _clipboardRevision);
        IntPtr dib = IntPtr.Zero;
        try
        {
            dib = ClipboardImage.BuildDib(image);
            ClipboardImage.Place(dib);
            return true;
        }
        catch
        {
            ClipboardImage.Free(dib);
            return false;
        }
    }

    /// <summary>%APPDATA%\WinSnipper — logs, and the deliberate-quit marker.</summary>
    public static string StateDir
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinSnipper");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>
    /// Written when the user quits on purpose (tray Exit) and cleared on every
    /// startup. The watchdog only relaunches WinSnipper when this is absent —
    /// so a crash comes back and a deliberate quit stays quit.
    /// </summary>
    public static string QuitMarkerPath => Path.Combine(StateDir, "user-quit.flag");

    public static void MarkUserQuit()
    {
        try { File.WriteAllText(QuitMarkerPath, DateTime.Now.ToString("O")); } catch { }
    }

    public static void ClearUserQuit()
    {
        try { File.Delete(QuitMarkerPath); } catch { }
    }

    /// <summary>
    /// One line per lifecycle event in %APPDATA%\WinSnipper\session.log. This is
    /// what turns "it disappeared again" into a timestamp and a reason: a run
    /// that ends without an "exit" line was killed or crashed hard.
    /// </summary>
    public static void LogSession(string message)
    {
        try
        {
            string path = Path.Combine(StateDir, "session.log");
            if (File.Exists(path) && new FileInfo(path).Length > 256_000)
                File.Delete(path);
            File.AppendAllText(path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] pid={Environment.ProcessId} {message}{Environment.NewLine}");
        }
        catch
        {
            // logging must never take the app down with it
        }
    }

    /// <summary>Appends to %APPDATA%\WinSnipper\crash.log (trimmed at ~1 MB).</summary>
    public static void LogCrash(string source, Exception ex)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WinSnipper");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "crash.log");
            if (File.Exists(path) && new FileInfo(path).Length > 1_000_000)
                File.Delete(path);
            File.AppendAllText(path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // logging must never crash the crash handler
        }
    }

    /// <summary>Puts a file on the clipboard (pasteable into Explorer, chats, uploads).</summary>
    public static bool TrySetClipboardFile(string path)
    {
        Interlocked.Increment(ref _clipboardRevision);
        try { Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { path }); return true; }
        catch { return false; }
    }

    public static bool TrySetClipboardText(string text)
    {
        Interlocked.Increment(ref _clipboardRevision);
        try { Clipboard.SetText(text); return true; }
        catch { return false; }
    }
}
