// ClaudeRand: farbiger Bildschirmrand als Claude-Status.
//   ClaudeRand.exe        Waechter: zeigt den Rand, solange das Claude-Fenster offen ist
//   ClaudeRand.exe hook   wird von Claude Code aufgerufen, liest ein Ereignis von stdin
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: AssemblyTitle("ClaudeRand")]
[assembly: AssemblyVersion("1.0.0.0")]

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
        bool first;
        using (new Mutex(true, @"Local\ClaudeRandWatcher", out first))
        {
            if (!first) return 0;
            Application.EnableVisualStyles();
            Application.Run(new Watcher());
        }
        return 0;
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
    public const int Thickness = 6; // volle Farbe direkt am Rand (Pixel)
    public const int Fade = 40;     // danach Verlauf bis ganz durchsichtig (Pixel)
    static readonly Color Orange = Color.FromArgb(255, 106, 0);
    static readonly Color Yellow = Color.FromArgb(255, 230, 0);
    static readonly Color Red = Color.FromArgb(255, 0, 30);
    static readonly Color Green = Color.FromArgb(0, 200, 83);

    readonly List<Strip> strips = new List<Strip>();
    readonly System.Windows.Forms.Timer poll = new System.Windows.Forms.Timer { Interval = 250 };
    readonly System.Windows.Forms.Timer pulse = new System.Windows.Forms.Timer { Interval = 80 };
    readonly Dictionary<string, SessionState> known = new Dictionary<string, SessionState>();
    string layout = "";
    int ticks;
    bool windowOpen;
    Color? shown;

    public Watcher()
    {
        poll.Tick += delegate { try { Tick(); } catch { } };
        pulse.Tick += delegate { Pulse(); };
        poll.Start();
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
        Show(windowOpen ? CurrentColor() : null, second);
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
