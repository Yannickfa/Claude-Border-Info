// ClaudeRand: farbiger Bildschirmrand als Claude-Status.
// Eine einzige, offen sichtbare Datei; sie packt nichts aus und versteckt nichts.
//   ClaudeRand.exe             Doppelklick: fragt, ob installiert werden soll (ausserhalb des Installationsordners)
//                              bzw. zeigt den Rand (als installierte Kopie)
//   ClaudeRand.exe /install    installieren oder aktualisieren
//   ClaudeRand.exe /uninstall  entfernen
//   ClaudeRand.exe /update     sofort nach einer neuen Version suchen
//   ClaudeRand.exe hook        wird von Claude Code aufgerufen, liest ein Ereignis von stdin
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("ClaudeRand")]
[assembly: AssemblyVersion("1.0.0.0")]
// Muss zum Tag des GitHub-Releases passen (dort mit "v" davor), sonst stimmt die Update-Suche nicht
[assembly: AssemblyInformationalVersion("1.0.0")]

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "hook")
        {
            // Ein Fehler hier darf Claude nie stoeren: immer 0, nie eine Ausgabe.
            try { Hook.Run(); } catch { }
            return 0;
        }
        // Als Installer handeln bei ausdruecklicher Option oder bei Doppelklick ausserhalb des Ordners
        string a0 = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        bool asInstaller = a0 == "/install" || a0 == "install" || a0 == "/uninstall"
            || a0 == "uninstall" || a0 == "/quiet" || a0 == "/test";
        if (asInstaller || (args.Length == 0 && !InInstallDir()))
            return Setup.Run(args);
        if (a0 == "/update") return CheckNow();

        bool first;
        using (new Mutex(true, @"Local\ClaudeRandWatcher", out first))
        {
            if (!first) return 0;
            Application.EnableVisualStyles();
            Application.Run(new Watcher());
        }
        return 0;
    }

    /// Update-Suche von Hand, mit Rueckmeldung auch ohne neue Version
    static int CheckNow()
    {
        Application.EnableVisualStyles();
        try
        {
            Updater.Release r = Updater.Find();
            if (r != null) Application.Run(new UpdatePopup(r));
            else MessageBox.Show("ClaudeRand ist aktuell (Version " + Updater.Pretty(Updater.Current) + ").",
                "ClaudeRand", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        catch (Exception e)
        {
            MessageBox.Show("Die Update-Suche hat nicht geklappt:\n\n" + e.GetBaseException().Message,
                "ClaudeRand", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    /// Laeuft diese Datei schon aus dem Installationsordner? Dann ist sie der Waechter.
    static bool InInstallDir()
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude-rand");
            return string.Equals(Path.GetDirectoryName(Application.ExecutablePath), dir,
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}

/// Status einer Claude-Sitzung. Enthaelt bewusst keine Chat-Inhalte.
class SessionState
{
    public string status = "idle";            // work | done | error | idle
    public List<string> pending = new List<string>(); // offene Bestaetigungen
    public int pid;                           // zugehoeriger claude-Prozess
    public string time;

    [ScriptIgnore]
    public bool Finished
    {
        get { return pending.Count == 0 && (status == "done" || status == "error"); }
    }

    /// Mitten in der Arbeit verschwunden, ohne sich abzumelden
    [ScriptIgnore]
    public bool Crashed
    {
        get
        {
            return (pending.Count > 0 || status == "work") && pid != 0 && !Native.IsClaude(pid);
        }
    }
}

static class Store
{
    public static readonly string Dir =
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "state");

    public static JavaScriptSerializer Json()
    {
        return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 1000 };
    }

    public static string[] Files()
    {
        return Directory.Exists(Dir) ? Directory.GetFiles(Dir, "*.json") : new string[0];
    }

    /// null, wenn die Datei fehlt, gerade geschrieben wird oder kaputt ist.
    public static SessionState Read(string file)
    {
        try
        {
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read,
                                           FileShare.ReadWrite | FileShare.Delete))
            using (var r = new StreamReader(fs, Encoding.UTF8))
            {
                var s = Json().Deserialize<SessionState>(r.ReadToEnd());
                if (s != null && s.pending == null) s.pending = new List<string>();
                return s;
            }
        }
        catch { return null; }
    }

    public static void Write(string file, SessionState s)
    {
        byte[] data = new UTF8Encoding(false).GetBytes(Json().Serialize(s));
        for (int i = 0; ; i++)
        {
            try
            {
                using (var fs = new FileStream(file, FileMode.Create, FileAccess.Write,
                                               FileShare.Read | FileShare.Delete))
                    fs.Write(data, 0, data.Length);
                return;
            }
            catch (IOException) { if (i >= 10) throw; Thread.Sleep(20); }
        }
    }

    public static void Delete(string file)
    {
        try { File.Delete(file); } catch { }
    }
}

static class Hook
{
    public static void Run()
    {
        string text;
        using (var r = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8))
            text = r.ReadToEnd();
        var e = Store.Json().DeserializeObject(text) as Dictionary<string, object>;
        if (e == null) return;

        string id = "";
        foreach (char c in Str(e, "session_id"))
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_') id += c;
        if (id == "") return;

        Directory.CreateDirectory(Store.Dir);
        // Parallele Hooks nacheinander abarbeiten
        using (var m = new Mutex(false, @"Local\ClaudeRandState"))
        {
            bool own;
            try { own = m.WaitOne(3000); } catch (AbandonedMutexException) { own = true; }
            if (!own) return;
            try { Apply(e, Path.Combine(Store.Dir, id + ".json")); }
            finally { m.ReleaseMutex(); }
        }
    }

    static void Apply(Dictionary<string, object> e, string file)
    {
        SessionState s = Store.Read(file) ?? new SessionState();
        string agent = Str(e, "agent_id") + "|";
        string tool = Str(e, "tool_name");

        switch (Str(e, "hook_event_name"))
        {
            case "UserPromptSubmit":
                s.status = "work";
                s.pending.Clear();
                // Gruen und Rot gelten nur bis zur naechsten Aufgabe, auch aus anderen Sitzungen
                foreach (string f in Store.Files())
                {
                    if (string.Equals(f, file, StringComparison.OrdinalIgnoreCase)) continue;
                    SessionState o = Store.Read(f);
                    if (o != null && (o.Finished || o.Crashed)) Store.Delete(f);
                }
                break;
            case "PreToolUse":
                s.status = "work";
                if (IsQuestion(tool)) Add(s, Key(agent, tool, e));
                break;
            case "PermissionRequest":
                s.status = "work";
                Add(s, Key(agent, tool, e));
                break;
            case "PostToolUse":
            case "PostToolUseFailure":
            case "PermissionDenied":
                s.status = "work";
                s.pending.Remove(Key(agent, tool, e));
                break;
            case "PostToolBatch":
                // Alle Tools dieses Agenten sind durch, also auch abgelehnte
                s.status = "work";
                s.pending.RemoveAll(p => p.StartsWith(agent, StringComparison.Ordinal));
                break;
            case "SubagentStop":
                s.pending.RemoveAll(p => p.StartsWith(agent, StringComparison.Ordinal));
                break;
            case "Elicitation":
                s.status = "work";
                Add(s, agent + "mcp:" + Str(e, "mcp_server_name"));
                break;
            case "ElicitationResult":
                s.status = "work";
                s.pending.Remove(agent + "mcp:" + Str(e, "mcp_server_name"));
                break;
            case "Stop":
                s.status = "done";
                s.pending.Clear();
                break;
            case "StopFailure":
                s.status = "error";
                s.pending.Clear();
                break;
            case "Interrupt":
                // Nur ein Abbruch, der nicht vom Nutzer kommt, ist ein Fehler
                string source = Str(e, "source");
                s.status = source == "" || source == "user" ? "idle" : "error";
                s.pending.Clear();
                break;
            case "SessionEnd":
                // Die App beendet ruhende Sitzungen von selbst: Gruen und Rot sollen das ueberleben
                if (!s.Finished || Str(e, "reason") == "clear") Store.Delete(file);
                return;
            default:
                return;
        }
        s.pid = Native.FindClaudeParent();
        s.time = DateTime.Now.ToString("s");
        Store.Write(file, s);
    }

    static bool IsQuestion(string tool)
    {
        return tool == "AskUserQuestion" || tool == "ExitPlanMode";
    }

    static void Add(SessionState s, string key)
    {
        if (!s.pending.Contains(key)) s.pending.Add(key);
    }

    static string Key(string agent, string tool, Dictionary<string, object> e)
    {
        // Bei Fragen aendert die Antwort die Eingabe, deshalb dort ohne Hash
        if (IsQuestion(tool)) return agent + tool;
        object input;
        e.TryGetValue("tool_input", out input);
        var sb = new StringBuilder();
        Canon(input, sb);
        using (var sha = SHA256.Create())
            return agent + tool + "|" + BitConverter.ToString(
                sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())), 0, 8).Replace("-", "");
    }

    /// Eindeutige Textform, unabhaengig von der Reihenfolge der Felder
    static void Canon(object o, StringBuilder sb)
    {
        var d = o as Dictionary<string, object>;
        if (d != null)
        {
            var keys = new List<string>(d.Keys);
            keys.Sort(StringComparer.Ordinal);
            sb.Append('{');
            foreach (string k in keys) { sb.Append(k.Length).Append(':').Append(k).Append('='); Canon(d[k], sb); }
            sb.Append('}');
            return;
        }
        if (o is IEnumerable && !(o is string))
        {
            sb.Append('[');
            foreach (object x in (IEnumerable)o) { Canon(x, sb); sb.Append(','); }
            sb.Append(']');
            return;
        }
        string v = Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture);
        sb.Append(v.Length).Append(':').Append(v);
    }

    static string Str(Dictionary<string, object> e, string key)
    {
        object v;
        return e.TryGetValue(key, out v) && v is string ? (string)v : "";
    }
}

class Watcher : ApplicationContext
{
    public const int Thickness = 2; // volle Farbe direkt am Rand (Pixel)
    public const int Fade = 13;     // danach Verlauf bis ganz durchsichtig (Pixel)
    const int HideAfter = 45;       // ohne laufende Aufgabe den Rand ausblenden (Sekunden)
    const int UpdateAfter = 60;     // so lange nach dem Start nach Updates suchen (Sekunden)
    const int UpdateEvery = 3600;   // danach regelmaessig weitersuchen (Sekunden)
    const int UpdateRetry = 600;    // ohne Internet so lange bis zum naechsten Versuch (Sekunden)
    static readonly Color Orange = Color.FromArgb(255, 106, 0);
    static readonly Color Yellow = Color.FromArgb(255, 230, 0);
    static readonly Color Red = Color.FromArgb(255, 0, 30);
    static readonly Color Green = Color.FromArgb(0, 200, 83);

    readonly List<Strip> strips = new List<Strip>();
    readonly System.Windows.Forms.Timer poll = new System.Windows.Forms.Timer { Interval = 250 };
    readonly System.Windows.Forms.Timer pulse = new System.Windows.Forms.Timer { Interval = 80 };
    readonly System.Windows.Forms.Timer update = new System.Windows.Forms.Timer { Interval = UpdateAfter * 1000 };
    readonly Dictionary<string, SessionState> known = new Dictionary<string, SessionState>();
    readonly Stopwatch idle = Stopwatch.StartNew(); // Zeit seit der letzten laufenden Aufgabe
    UpdatePopup popup;
    string offered; // schon gezeigte Version: nach "Jetzt nicht" erst beim naechsten Start wieder fragen
    string layout = "";
    int ticks;
    bool windowOpen;
    Color? shown;

    public Watcher()
    {
        poll.Tick += delegate { try { Tick(); } catch { } };
        pulse.Tick += delegate { Pulse(); };
        poll.Start();
        update.Tick += delegate { update.Stop(); CheckForUpdate(); };
        update.Start();
    }

    /// Im Hintergrund, damit der Rand nicht stockt
    void CheckForUpdate()
    {
        if (popup != null && !popup.IsDisposed) // Fenster ist noch offen
        {
            update.Interval = UpdateEvery * 1000;
            update.Start();
            return;
        }
        var w = new BackgroundWorker();
        w.DoWork += delegate(object s, DoWorkEventArgs e)
        {
            Updater.Clean();
            e.Result = Updater.Find();
        };
        w.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs e)
        {
            // Bei einem Fehler, z. B. ohne Internet, still und frueher nochmal versuchen
            update.Interval = (e.Error != null ? UpdateRetry : UpdateEvery) * 1000;
            update.Start();
            var r = e.Error == null ? (Updater.Release)e.Result : null;
            if (r == null || r.Version == offered) return;
            offered = r.Version;
            popup = new UpdatePopup(r);
            popup.Show();
        };
        w.RunWorkerAsync();
    }

    void Tick()
    {
        bool second = ticks++ % 4 == 0;
        if (second)
        {
            windowOpen = Native.ClaudeWindowOpen();
            if (!windowOpen && !Native.ClaudeAppRunning())
            {
                foreach (string f in Store.Files()) Store.Delete(f);
                known.Clear();
            }
        }
        Color? color = CurrentColor(); // immer auswerten, damit die Wartezeit stimmt
        Show(windowOpen ? color : null, second);
    }

    Color? CurrentColor()
    {
        bool work = false, wait = false, done = false, error = false;
        var files = new List<string>(Store.Files());
        foreach (string f in new List<string>(known.Keys))
            if (!files.Contains(f)) known.Remove(f);
        foreach (string f in files)
        {
            SessionState s = Store.Read(f);
            if (s != null) known[f] = s;
            else if (!known.TryGetValue(f, out s)) continue; // wird gerade geschrieben
            if (s.Crashed) error = true;
            else if (s.pending.Count > 0) wait = true;
            else if (s.status == "error") error = true;
            else if (s.status == "done") done = true;
            else if (s.status == "work") work = true;
        }
        if (wait || work) idle.Restart();
        else if (idle.Elapsed.TotalSeconds >= HideAfter) return null;
        if (wait) return Yellow;
        if (error) return Red;
        if (work) return Orange;
        if (done) return Green;
        return null;
    }

    void Show(Color? color, bool raise)
    {
        if (color == null)
        {
            if (shown != null) foreach (Strip s in strips) s.Hide();
            pulse.Stop();
            shown = null;
            return;
        }
        bool rebuilt = Layout();
        if (rebuilt || shown != color)
        {
            foreach (Strip s in strips)
            {
                s.Draw(color.Value);
                if (!s.Visible) s.Show();
            }
            pulse.Enabled = color == Orange;
            shown = color;
            raise = true;
        }
        if (raise) foreach (Strip s in strips) s.Place();
    }

    /// Baut die Streifen neu, wenn sich die Bildschirme geaendert haben
    bool Layout()
    {
        Screen[] screens = Screen.AllScreens;
        string now = "";
        foreach (Screen s in screens) now += s.Bounds + ";";
        if (now == layout) return false;
        layout = now;
        foreach (Strip s in strips) s.Dispose();
        strips.Clear();
        foreach (Screen s in screens)
        {
            Rectangle b = s.Bounds;
            int t = Thickness + Fade;
            strips.Add(new Strip(b, new Rectangle(b.Left, b.Top, b.Width, t)));
            strips.Add(new Strip(b, new Rectangle(b.Left, b.Bottom - t, b.Width, t)));
            strips.Add(new Strip(b, new Rectangle(b.Left, b.Top + t, t, b.Height - 2 * t)));
            strips.Add(new Strip(b, new Rectangle(b.Right - t, b.Top + t, t, b.Height - 2 * t)));
        }
        return true;
    }

    void Pulse()
    {
        double phase = Environment.TickCount / 1000.0 * Math.PI; // 2 Sekunden pro Welle
        double o = 0.8 + 0.2 * Math.Sin(phase);
        foreach (Strip s in strips) s.Blend(o);
    }
}

/// Ein Randstreifen: immer oben, laesst Klicks durch, bekommt nie den Fokus
class Strip : Form
{
    readonly Rectangle screen, area;
    IntPtr dc, bitmap, oldBitmap;

    public Strip(Rectangle screenBounds, Rectangle r)
    {
        screen = screenBounds;
        area = r;
        Text = "ClaudeRand";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Bounds = r;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams p = base.CreateParams;
            // TOPMOST | TRANSPARENT | TOOLWINDOW | LAYERED | NOACTIVATE
            p.ExStyle |= 0x8 | 0x20 | 0x80 | 0x80000 | 0x08000000;
            return p;
        }
    }

    /// Zeichnet den Verlauf: aussen volle Farbe, nach innen immer durchsichtiger
    public void Draw(Color c)
    {
        int w = area.Width, h = area.Height;
        var px = new int[w * h];
        for (int y = 0; y < h; y++)
        {
            int sy = area.Y + y - screen.Y;
            int dy = Math.Min(sy, screen.Height - 1 - sy);
            for (int x = 0; x < w; x++)
            {
                int sx = area.X + x - screen.X;
                // Abstand zur naechsten Bildschirmkante, so passen auch die Ecken
                int d = Math.Min(dy, Math.Min(sx, screen.Width - 1 - sx));
                double f = 1;
                if (d >= Watcher.Thickness)
                {
                    f = 1 - (d - Watcher.Thickness + 1) / (double)(Watcher.Fade + 1);
                    f *= f; // weich auslaufen
                }
                // Windows erwartet mit der Deckkraft vormultiplizierte Farben
                px[y * w + x] = (int)(255 * f) << 24 | (int)(c.R * f) << 16
                              | (int)(c.G * f) << 8 | (int)(c.B * f);
            }
        }
        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
        {
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h),
                ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            Marshal.Copy(px, 0, data.Scan0, px.Length);
            bmp.UnlockBits(data);
            FreeBitmap();
            dc = Native.CreateCompatibleDC(IntPtr.Zero);
            bitmap = bmp.GetHbitmap(Color.FromArgb(0));
            oldBitmap = Native.SelectObject(dc, bitmap);
        }
        Blend(1);
    }

    /// Gesamte Deckkraft des Streifens, 0 bis 1
    public void Blend(double opacity)
    {
        if (dc != IntPtr.Zero) Native.UpdateLayered(Handle, dc, area, (byte)(255 * opacity));
    }

    void FreeBitmap()
    {
        if (dc == IntPtr.Zero) return;
        Native.SelectObject(dc, oldBitmap);
        Native.DeleteObject(bitmap);
        Native.DeleteDC(dc);
        dc = IntPtr.Zero;
    }

    protected override void Dispose(bool disposing)
    {
        FreeBitmap();
        base.Dispose(disposing);
    }

    public void Place()
    {
        // HWND_TOPMOST, SWP_NOACTIVATE
        Native.SetWindowPos(Handle, new IntPtr(-1), area.X, area.Y, area.Width, area.Height, 0x10);
    }
}

static class Native
{
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)]
    struct PBI { public IntPtr Exit, Peb, Affinity, Priority, Pid, Parent; }

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint f);
    [DllImport("user32.dll")]
    static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dstDc, ref Point pos, ref Size size,
        IntPtr srcDc, ref Point src, int key, ref int blend, int flags);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder s, ref int n);
    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(IntPtr h, int cls, ref PBI info, int size, out int len);

    public static void UpdateLayered(IntPtr h, IntPtr dc, Rectangle area, byte alpha)
    {
        Point pos = area.Location, src = Point.Empty;
        Size size = area.Size;
        // BLENDFUNCTION: AC_SRC_OVER, 0, Deckkraft, AC_SRC_ALPHA
        int blend = alpha << 16 | 1 << 24;
        UpdateLayeredWindow(h, IntPtr.Zero, ref pos, ref size, dc, ref src, 0, ref blend, 2);
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

    /// Titelleiste einfaerben; was die Windows-Version nicht kennt, ignoriert sie
    public static void CaptionColor(IntPtr h, Color back, Color text, bool dark)
    {
        int b = ColorTranslator.ToWin32(back), t = ColorTranslator.ToWin32(text), d = dark ? 1 : 0;
        DwmSetWindowAttribute(h, 20, ref d, 4); // DWMWA_USE_IMMERSIVE_DARK_MODE
        DwmSetWindowAttribute(h, 35, ref b, 4); // DWMWA_CAPTION_COLOR
        DwmSetWindowAttribute(h, 36, ref t, 4); // DWMWA_TEXT_COLOR
    }

    static string PathOf(int pid)
    {
        IntPtr h = OpenProcess(0x1000, false, pid); // QUERY_LIMITED_INFORMATION
        if (h == IntPtr.Zero) return "";
        try
        {
            var sb = new StringBuilder(1024);
            int n = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : "";
        }
        finally { CloseHandle(h); }
    }

    public static bool IsClaude(int pid)
    {
        return PathOf(pid).EndsWith(@"\claude.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// Die Desktop-App, nicht das gleichnamige Claude-Code-Programm
    static bool IsApp(int pid)
    {
        string p = PathOf(pid);
        return p.EndsWith(@"\claude.exe", StringComparison.OrdinalIgnoreCase)
            && (p.IndexOf(@"\WindowsApps\Claude_", StringComparison.OrdinalIgnoreCase) >= 0
             || p.IndexOf(@"\AnthropicClaude\", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    public static bool ClaudeAppRunning()
    {
        bool found = false;
        foreach (Process p in Process.GetProcessesByName("claude"))
            using (p) if (!found && IsApp(p.Id)) found = true;
        return found;
    }

    public static bool ClaudeWindowOpen()
    {
        bool found = false;
        EnumWindows(delegate(IntPtr h, IntPtr l)
        {
            if (!IsWindowVisible(h)) return true;
            var cls = new StringBuilder(64);
            GetClassName(h, cls, 64);
            if (cls.ToString() != "Chrome_WidgetWin_1") return true;
            if (!IsIconic(h)) // Minimiert zaehlt als offen, winzige Hilfsfenster nicht
            {
                RECT r;
                GetWindowRect(h, out r);
                if (r.R - r.L < 200 || r.B - r.T < 200) return true;
            }
            int pid;
            GetWindowThreadProcessId(h, out pid);
            found = IsApp(pid);
            return !found;
        }, IntPtr.Zero);
        return found;
    }

    /// Sucht den claude-Prozess, der diesen Hook gestartet hat (0 = unbekannt)
    public static int FindClaudeParent()
    {
        int pid = Process.GetCurrentProcess().Id;
        for (int i = 0; i < 5; i++)
        {
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return 0;
            var info = new PBI();
            int len, rc = NtQueryInformationProcess(h, 0, ref info, Marshal.SizeOf(typeof(PBI)), out len);
            CloseHandle(h);
            if (rc != 0) return 0;
            pid = info.Parent.ToInt32();
            if (IsClaude(pid)) return pid;
        }
        return 0;
    }
}

/// Sucht im GitHub-Repo nach einer neueren Version und laedt sie auf Wunsch herunter.
/// Es werden keine Daten ueber den Nutzer gesendet.
static class Updater
{
    const string Repo = "Yannickfa/ClaudeRand";
    const string Asset = "ClaudeRand.exe";
    const int MaxBytes = 20 * 1024 * 1024;

    public class Release
    {
        public string Version, Url, Sha256;
    }

    public static string Current
    {
        get
        {
            return ((AssemblyInformationalVersionAttribute)Attribute.GetCustomAttribute(
                Assembly.GetExecutingAssembly(), typeof(AssemblyInformationalVersionAttribute))).InformationalVersion;
        }
    }

    /// "1.0.0-beta.2" lesbar machen
    public static string Pretty(string version)
    {
        return version.Replace("-beta.", " Beta ");
    }

    /// Die neueste passende Version, oder null, wenn schon alles aktuell ist
    public static Release Find()
    {
        string text = Encoding.UTF8.GetString(Fetch("https://api.github.com/repos/" + Repo + "/releases?per_page=30"));
        var list = Store.Json().DeserializeObject(text) as object[];
        if (list == null) throw new Exception("Unerwartete Antwort von GitHub.");
        Release best = null;
        foreach (object o in list)
        {
            var r = o as Dictionary<string, object>;
            if (r == null || true.Equals(Get(r, "draft"))) continue;
            string version = (Get(r, "tag_name") as string ?? "").TrimStart('v');
            if (!Valid(version)) continue;
            // Vorabversionen nur anbieten, wenn man selbst eine benutzt
            bool beta = version.Contains("-") || true.Equals(Get(r, "prerelease"));
            if (beta && !Current.Contains("-")) continue;
            if (Compare(version, best == null ? Current : best.Version) <= 0) continue;
            foreach (object a in Get(r, "assets") as object[] ?? new object[0])
            {
                var asset = a as Dictionary<string, object>;
                if (asset == null || Get(asset, "name") as string != Asset) continue;
                string url = Get(asset, "browser_download_url") as string ?? "";
                string digest = Get(asset, "digest") as string ?? "";
                // Ohne Pruefsumme oder von anderswo wird nichts angeboten
                if (!url.StartsWith("https://github.com/" + Repo + "/releases/download/", StringComparison.Ordinal)
                    || !digest.StartsWith("sha256:", StringComparison.Ordinal)) continue;
                best = new Release { Version = version, Url = url, Sha256 = digest.Substring(7) };
            }
        }
        return best;
    }

    /// Laedt die Datei, prueft sie und liefert ihren Pfad
    public static string Download(Release r)
    {
        byte[] data = Fetch(r.Url);
        string hash;
        using (var sha = SHA256.Create())
            hash = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "");
        if (!string.Equals(hash, r.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new Exception("Die Pr\u00fcfsumme stimmt nicht.");
        Directory.CreateDirectory(TempDir);
        string file = Path.Combine(TempDir, Asset);
        File.WriteAllBytes(file, data);
        return file;
    }

    static string TempDir { get { return Path.Combine(Path.GetTempPath(), "ClaudeRand-Update"); } }

    /// Raeumt die Datei des letzten Updates weg
    public static void Clean()
    {
        try { if (Directory.Exists(TempDir)) Directory.Delete(TempDir, true); } catch { }
    }

    static byte[] Fetch(string url)
    {
        ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
        var q = (HttpWebRequest)WebRequest.Create(url);
        q.UserAgent = "ClaudeRand"; // GitHub verlangt einen Namen
        q.Timeout = q.ReadWriteTimeout = 20000;
        using (WebResponse a = q.GetResponse())
        using (Stream s = a.GetResponseStream())
        using (var m = new MemoryStream())
        {
            var buffer = new byte[65536];
            int n;
            while ((n = s.Read(buffer, 0, buffer.Length)) > 0)
            {
                m.Write(buffer, 0, n);
                if (m.Length > MaxBytes) throw new Exception("Die Antwort ist zu gro\u00df.");
            }
            return m.ToArray();
        }
    }

    static object Get(Dictionary<string, object> d, string key)
    {
        object v;
        return d.TryGetValue(key, out v) ? v : null;
    }

    static bool Valid(string v)
    {
        return Regex.IsMatch(v, @"^\d{1,6}\.\d{1,6}\.\d{1,6}(-[0-9A-Za-z]+(\.[0-9A-Za-z]+)*)?$");
    }

    /// Groesser 0, wenn a neuer ist. Eine Beta ist aelter als die fertige Version.
    public static int Compare(string a, string b)
    {
        string[] x = a.Split(new[] { '-' }, 2), y = b.Split(new[] { '-' }, 2);
        int c = CompareParts(x[0], y[0]);
        if (c != 0) return c;
        if (x.Length != y.Length) return y.Length - x.Length;
        return x.Length == 1 ? 0 : CompareParts(x[1], y[1]);
    }

    static int CompareParts(string a, string b)
    {
        string[] x = a.Split('.'), y = b.Split('.');
        for (int i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            int m, n;
            bool xn = int.TryParse(x[i], out m), yn = int.TryParse(y[i], out n);
            int c = xn && yn ? m.CompareTo(n) : xn ? -1 : yn ? 1 : string.CompareOrdinal(x[i], y[i]);
            if (c != 0) return c;
        }
        return x.Length - y.Length;
    }
}

/// Claude-Farben, weiss oder schwarz passend zum App-Modus von Windows
static class Theme
{
    public static bool Dark;
    public static readonly Color Clay = Color.FromArgb(198, 97, 63);
    public static readonly Color ClayDark = Color.FromArgb(173, 80, 49);
    public static Color Back { get { return Dark ? Color.FromArgb(20, 20, 19) : Color.White; } }
    public static Color Soft { get { return Dark ? Color.FromArgb(48, 48, 46) : Color.FromArgb(240, 238, 230); } }
    public static Color Line { get { return Dark ? Color.FromArgb(94, 93, 89) : Color.FromArgb(209, 207, 197); } }
    public static Color Ink { get { return Dark ? Color.FromArgb(250, 249, 245) : Color.FromArgb(20, 20, 19); } }
    public static Color Gray { get { return Dark ? Color.FromArgb(176, 174, 165) : Color.FromArgb(94, 93, 89); } }

    public static void Load()
    {
        object v = null;
        try
        {
            v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1);
        }
        catch { }
        Dark = v is int && (int)v == 0;
    }
}

/// Flacher, runder Knopf in den Claude-Farben
class ClaudeButton : Button
{
    readonly bool main;
    bool hover, down;

    public ClaudeButton(bool isMain) { main = isMain; Cursor = Cursors.Hand; }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Theme.Back);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool lit = Enabled && (hover || down);
        Color fill = main ? (lit ? Theme.ClayDark : Theme.Clay) : (lit ? Theme.Soft : Theme.Back);
        Color text = main ? Color.White : Theme.Ink;
        if (!Enabled) { fill = Theme.Soft; text = Theme.Gray; }
        float d = Height / 2f;
        using (var path = new GraphicsPath())
        {
            var b = new RectangleF(1, 1, Width - 3, Height - 3);
            path.AddArc(b.Left, b.Top, d, d, 180, 90);
            path.AddArc(b.Right - d, b.Top, d, d, 270, 90);
            path.AddArc(b.Right - d, b.Bottom - d, d, d, 0, 90);
            path.AddArc(b.Left, b.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
            // Dunkler Rand zeigt bei Tastaturbedienung den gewaehlten Knopf
            bool focus = Focused && ShowFocusCues;
            if (focus || !main)
                using (var pen = new Pen(focus ? Theme.Ink : Theme.Line, focus ? 2 : 1)) g.DrawPath(pen, path);
        }
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
}

/// Kleines Fenster unten rechts: neue Version installieren oder jetzt nicht
class UpdatePopup : Form
{
    readonly Updater.Release release;
    readonly Label info = new Label();
    readonly Button install = new ClaudeButton(true), later = new ClaudeButton(false);

    public UpdatePopup(Updater.Release r)
    {
        release = r;
        float k;
        using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f;
        Func<int, int> px = v => (int)(v * k);

        Text = "ClaudeRand";
        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Segoe UI", 9.5f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowIcon = false;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(px(370), px(158));

        var title = new Label
        {
            Text = "Neues Update verf\u00fcgbar",
            Font = new Font("Georgia", 14f),
            Bounds = new Rectangle(px(16), px(14), px(338), px(28))
        };
        info.Bounds = new Rectangle(px(16), px(46), px(338), px(58));
        info.Text = "Neue Version: " + Updater.Pretty(r.Version)
            + "\nInstalliert: " + Updater.Pretty(Updater.Current);
        install.Text = "Installieren";
        install.Bounds = new Rectangle(px(118), px(112), px(114), px(32));
        later.Text = "Jetzt nicht";
        later.Bounds = new Rectangle(px(240), px(112), px(114), px(32));
        install.Click += delegate { Start(); };
        later.Click += delegate { Close(); };
        CancelButton = later;
        Controls.AddRange(new Control[] { title, info, install, later });

        Rectangle area = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(area.Right - Width - px(24), area.Bottom - Height - px(24));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTheme();
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == 0x1A) ApplyTheme(); // WM_SETTINGCHANGE: Hell/Dunkel wurde umgestellt
    }

    void ApplyTheme()
    {
        Theme.Load();
        BackColor = Theme.Back;
        ForeColor = Theme.Ink;
        info.ForeColor = Theme.Gray;
        Native.CaptionColor(Handle, Theme.Back, Theme.Ink, Theme.Dark);
        Invalidate(true);
    }

    // Beim Tippen nicht den Fokus wegnehmen
    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams p = base.CreateParams;
            p.ExStyle |= 0x8; // TOPMOST
            return p;
        }
    }

    void Start()
    {
        install.Enabled = later.Enabled = false;
        info.Text = "Version " + Updater.Pretty(release.Version) + " wird heruntergeladen \u2026";
        var w = new BackgroundWorker();
        w.DoWork += delegate(object s, DoWorkEventArgs e) { e.Result = Updater.Download(release); };
        w.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs e)
        {
            if (IsDisposed) return; // Fenster inzwischen geschlossen
            try
            {
                if (e.Error != null) throw e.Error;
                // Die neue Datei installiert sich selbst, beendet diese hier und startet neu
                Process.Start(new ProcessStartInfo((string)e.Result, "/install") { UseShellExecute = false });
                Close();
            }
            catch (Exception x)
            {
                info.Text = "Das Update hat nicht geklappt:\n" + x.GetBaseException().Message;
                install.Text = "Nochmal";
                install.Enabled = later.Enabled = true;
            }
        };
        w.RunWorkerAsync();
    }
}

/// Installiert, aktualisiert und entfernt ClaudeRand fuer den angemeldeten Nutzer.
/// Kopiert dafuer diese laufende Datei selbst, ohne etwas auszupacken.
static class Setup
{
    const string RegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ClaudeRand";
    static readonly string[] Events =
    {
        "UserPromptSubmit", "PreToolUse", "PermissionRequest", "PermissionDenied", "PostToolUse",
        "PostToolUseFailure", "PostToolBatch", "SubagentStop", "Elicitation", "ElicitationResult",
        "Stop", "StopFailure", "Interrupt", "SessionEnd"
    };

    static bool quiet, test;
    static string dir, exe, settings, shortcut;

    public static int Run(string[] args)
    {
        Application.EnableVisualStyles();
        string mode = "", home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].ToLowerInvariant();
            if (a == "/quiet") quiet = true;
            else if (a == "/install" || a == "install") mode = "/install";
            else if (a == "/uninstall" || a == "uninstall") mode = "/uninstall";
            else if (a == "/test" && i + 1 < args.Length)
            {
                test = true;
                home = startup = Path.GetFullPath(args[++i]);
            }
            else { Say("Unbekannte Option: " + args[i], MessageBoxIcon.Error); return 2; }
        }
        dir = Path.Combine(home, ".claude-rand");
        exe = Path.Combine(dir, "ClaudeRand.exe");
        settings = Path.Combine(home, ".claude", "settings.json");
        shortcut = Path.Combine(startup, "ClaudeRand.lnk");

        try
        {
            if (mode == "" && quiet) mode = "/install";
            if (mode == "") mode = Ask();
            if (mode == "/install") Install();
            else if (mode == "/uninstall") Uninstall();
            return 0;
        }
        catch (Exception e)
        {
            Say("Das hat nicht geklappt:\n\n" + e.GetBaseException().Message, MessageBoxIcon.Error);
            return 1;
        }
    }

    static string Ask()
    {
        if (File.Exists(exe))
        {
            DialogResult r = MessageBox.Show(
                "ClaudeRand ist schon installiert.\n\nJa = aktualisieren\nNein = entfernen",
                "ClaudeRand", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            return r == DialogResult.Yes ? "/install" : r == DialogResult.No ? "/uninstall" : "";
        }
        return MessageBox.Show(
            "ClaudeRand zeigt am Bildschirmrand, was Claude Code gerade macht.\n\n" +
            "Das Setup\n" +
            "  - installiert das Programm nach " + dir + "\n" +
            "  - startet es k\u00fcnftig mit Windows\n" +
            "  - tr\u00e4gt Status-Hooks in die Claude-Einstellungen ein\n\nJetzt installieren?",
            "ClaudeRand", MessageBoxButtons.OKCancel, MessageBoxIcon.Information)
            == DialogResult.OK ? "/install" : "";
    }

    static void Install()
    {
        // Zuerst pruefen: ist settings.json unlesbar, wird gar nichts veraendert
        Dictionary<string, object> json = ReadSettings();

        Directory.CreateDirectory(dir);
        StopWatcher();
        // Diese laufende Datei an ihren Platz kopieren (kein Auspacken, kein zweites Programm)
        string self = Application.ExecutablePath;
        if (!Same(self, exe))
        {
            byte[] bytes = File.ReadAllBytes(self);
            Retry(delegate { File.WriteAllBytes(exe, bytes); });
        }

        RemoveHooks(json, true);
        AddHooks(json);
        WriteSettings(json);

        // Ohne Autostart ist das Programm trotzdem nutzbar, deshalb hier nicht abbrechen
        string autostartError = null;
        try { WriteAutostart(); }
        catch (Exception e) { autostartError = e.GetBaseException().Message; }
        if (test) { if (autostartError != null) throw new Exception(autostartError); return; }
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RegKey))
        {
            k.SetValue("DisplayName", "ClaudeRand");
            k.SetValue("DisplayVersion", Updater.Current);
            k.SetValue("DisplayIcon", exe);
            k.SetValue("InstallLocation", dir);
            k.SetValue("UninstallString", "\"" + exe + "\" /uninstall");
            k.SetValue("QuietUninstallString", "\"" + exe + "\" /uninstall /quiet");
            k.SetValue("NoModify", 1);
            k.SetValue("NoRepair", 1);
        }
        // Ueber den Explorer, damit das Programm nicht an einem Terminal haengt
        Process.Start("explorer.exe", "\"" + exe + "\"");
        if (autostartError != null)
        {
            Say("ClaudeRand ist installiert und l\u00e4uft, startet aber nicht automatisch mit Windows.\n\n" +
                "Der Autostart-Eintrag konnte nicht angelegt werden:\n" + autostartError +
                "\n\nH\u00e4ufige Ursache ist ein Virenscanner. Wenn du ClaudeRand vertraust, lass es dort zu " +
                "und starte das Setup erneut.", MessageBoxIcon.Warning);
            return;
        }
        Say("ClaudeRand ist installiert und l\u00e4uft.\n\nEntfernen kannst du es in den Windows-Einstellungen unter Apps.",
            MessageBoxIcon.Information);
    }

    static void Uninstall()
    {
        string self = Application.ExecutablePath;
        if (!test && Same(Path.GetDirectoryName(self), dir))
        {
            // Eine laufende Datei kann sich nicht selbst loeschen: aus Temp weitermachen
            string copy = Path.Combine(Path.GetTempPath(), "ClaudeRand-Uninstall.exe");
            File.Copy(self, copy, true);
            Process.Start(copy, "/uninstall" + (quiet ? " /quiet" : ""));
            return;
        }
        if (!quiet && MessageBox.Show("ClaudeRand entfernen?", "ClaudeRand",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

        // Hooks zuerst, damit Claude keine geloeschte Datei mehr aufruft
        Dictionary<string, object> json = ReadSettings();
        if (RemoveHooks(json, false)) WriteSettings(json);
        StopWatcher();
        RemoveAutostart();
        if (Directory.Exists(dir)) Retry(delegate { Directory.Delete(dir, true); });
        if (test) return;
        Registry.CurrentUser.DeleteSubKeyTree(RegKey, false);
        Say("ClaudeRand ist entfernt.", MessageBoxIcon.Information);
    }

    // ---- Claude-Einstellungen -------------------------------------------------

    static Dictionary<string, object> ReadSettings()
    {
        if (!File.Exists(settings)) return new Dictionary<string, object>();
        string text = File.ReadAllText(settings);
        if (text.Trim() == "") return new Dictionary<string, object>();
        Dictionary<string, object> json = null;
        try
        {
            json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 1000 }
                .DeserializeObject(text) as Dictionary<string, object>;
        }
        catch (Exception) { }
        object hooks;
        if (json == null || (json.TryGetValue("hooks", out hooks) && !(hooks is Dictionary<string, object>)))
            throw new Exception("Die Claude-Einstellungen sind kein g\u00fcltiges JSON, es wurde nichts ver\u00e4ndert:\n" + settings);
        return json;
    }

    static void WriteSettings(Dictionary<string, object> json)
    {
        var sb = new StringBuilder();
        Print(json, sb, "");
        string text = sb.Append('\n').ToString();
        bool exists = File.Exists(settings);
        if (exists && File.ReadAllText(settings) == text) return;
        Directory.CreateDirectory(Path.GetDirectoryName(settings));
        if (exists)
            File.Copy(settings, settings + ".claude-rand-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".bak", true);
        Retry(delegate { File.WriteAllText(settings, text, new UTF8Encoding(false)); });
    }

    static void AddHooks(Dictionary<string, object> json)
    {
        object o;
        if (!json.TryGetValue("hooks", out o)) json["hooks"] = o = new Dictionary<string, object>();
        var hooks = (Dictionary<string, object>)o;
        foreach (string e in Events)
        {
            object old;
            var list = new List<object>();
            if (hooks.TryGetValue(e, out old) && old is object[]) list.AddRange((object[])old);
            var hook = new Dictionary<string, object>();
            hook["type"] = "command";
            hook["command"] = exe;
            hook["args"] = new object[] { "hook" };
            hook["timeout"] = 5;
            var entry = new Dictionary<string, object>();
            entry["hooks"] = new object[] { hook };
            list.Add(entry);
            hooks[e] = list.ToArray();
        }
    }

    /// Entfernt nur Hooks, die ClaudeRand.exe aufrufen.
    /// keepEmpty erhaelt die Reihenfolge, wenn sie gleich wieder eingetragen werden
    static bool RemoveHooks(Dictionary<string, object> json, bool keepEmpty)
    {
        object o;
        if (!json.TryGetValue("hooks", out o)) return false;
        var hooks = (Dictionary<string, object>)o;
        bool changed = false;
        foreach (string e in new List<string>(hooks.Keys))
        {
            var groups = hooks[e] as object[];
            if (groups == null) continue;
            var keep = new List<object>();
            bool hit = false;
            foreach (object g in groups)
            {
                var group = g as Dictionary<string, object>;
                object inner;
                if (group == null || !group.TryGetValue("hooks", out inner) || !(inner is object[]))
                { keep.Add(g); continue; }
                var rest = new List<object>();
                foreach (object h in (object[])inner) if (!IsOurs(h)) rest.Add(h);
                if (rest.Count == ((object[])inner).Length) { keep.Add(g); continue; }
                hit = true;
                if (rest.Count == 0) continue;
                group["hooks"] = rest.ToArray();
                keep.Add(group);
            }
            if (!hit) continue;
            changed = true;
            if (keep.Count == 0 && !keepEmpty) hooks.Remove(e); else hooks[e] = keep.ToArray();
        }
        if (changed && hooks.Count == 0) json.Remove("hooks");
        return changed;
    }

    static bool IsOurs(object hook)
    {
        var h = hook as Dictionary<string, object>;
        object c;
        return h != null && h.TryGetValue("command", out c) && c is string && Same((string)c, exe);
    }

    static void Print(object o, StringBuilder sb, string pad)
    {
        string inner = pad + "  ";
        var d = o as Dictionary<string, object>;
        var list = o as IEnumerable;
        if (o is string) PrintString((string)o, sb);
        else if (d != null)
        {
            if (d.Count == 0) { sb.Append("{}"); return; }
            string sep = "{\n";
            foreach (KeyValuePair<string, object> p in d)
            {
                sb.Append(sep).Append(inner);
                PrintString(p.Key, sb);
                sb.Append(": ");
                Print(p.Value, sb, inner);
                sep = ",\n";
            }
            sb.Append('\n').Append(pad).Append('}');
        }
        else if (list != null)
        {
            string sep = "[\n";
            foreach (object x in list) { sb.Append(sep).Append(inner); Print(x, sb, inner); sep = ",\n"; }
            if (sep == "[\n") sb.Append("[]"); else sb.Append('\n').Append(pad).Append(']');
        }
        else if (o == null) sb.Append("null");
        else if (o is bool) sb.Append((bool)o ? "true" : "false");
        else if (o is double) sb.Append(((double)o).ToString("R", CultureInfo.InvariantCulture));
        else sb.Append(Convert.ToString(o, CultureInfo.InvariantCulture));
    }

    static void PrintString(string s, StringBuilder sb)
    {
        sb.Append('"');
        foreach (char c in s)
        {
            if (c == '"' || c == '\\') sb.Append('\\').Append(c);
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\t') sb.Append("\\t");
            else if (c < ' ' || char.IsSurrogate(c)) sb.Append("\\u").Append(((int)c).ToString("x4"));
            else sb.Append(c);
        }
        sb.Append('"');
    }

    // ---- Autostart ------------------------------------------------------------

    const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "ClaudeRand";

    /// Traegt den automatischen Start mit Windows ein (sichtbar unter Task-Manager > Autostart).
    static void WriteAutostart()
    {
        if (test) { CreateShortcut(); return; } // im Testordner isoliert pruefbar
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKeyPath))
            k.SetValue(RunName, "\"" + exe + "\"");
    }

    static void RemoveAutostart()
    {
        // Verknuepfung aelterer Versionen aufraeumen
        if (File.Exists(shortcut)) { try { File.Delete(shortcut); } catch { } }
        if (test) return;
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
            if (k != null) k.DeleteValue(RunName, false);
    }

    // ---- Hilfen ---------------------------------------------------------------

    static void CreateShortcut()
    {
        Type t = Type.GetTypeFromProgID("WScript.Shell");
        object shell = Activator.CreateInstance(t);
        object l = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { shortcut });
        Type lt = l.GetType();
        lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, l, new object[] { exe });
        lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, l, new object[] { dir });
        lt.InvokeMember("Description", BindingFlags.SetProperty, null, l,
            new object[] { "Farbiger Bildschirmrand als Claude-Status" });
        lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, l, null);
    }

    static void StopWatcher()
    {
        // Installer und Waechter heissen beide "ClaudeRand": sich selbst niemals beenden
        int me = Process.GetCurrentProcess().Id;
        foreach (Process p in Process.GetProcessesByName("ClaudeRand"))
            using (p)
            {
                if (p.Id == me) continue;
                // Nur den laufenden Waechter an seinem Platz, nicht fremde Kopien
                try { if (Same(p.MainModule.FileName, exe)) { p.Kill(); p.WaitForExit(5000); } }
                catch (Exception) { } // gerade beendet oder fremder Nutzer
            }
    }

    /// Ein gerade laufender Hook kann Dateien kurz sperren
    static void Retry(Action a)
    {
        for (int i = 0; ; i++)
        {
            try { a(); return; }
            catch (Exception e)
            {
                if (i >= 20 || !(e is IOException || e is UnauthorizedAccessException)) throw;
                Thread.Sleep(150);
            }
        }
    }

    static bool Same(string a, string b)
    {
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    static void Say(string text, MessageBoxIcon icon)
    {
        if (quiet) (icon != MessageBoxIcon.Information ? Console.Error : Console.Out).WriteLine(text);
        else MessageBox.Show(text, "ClaudeRand", MessageBoxButtons.OK, icon);
    }
}
