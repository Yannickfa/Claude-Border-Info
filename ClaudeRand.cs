// Claude Border Info: farbiger Bildschirmrand als Claude-Status.
// Eine einzige, offen sichtbare Datei; sie packt nichts aus und versteckt nichts.
//   BorderInfo.exe             Doppelklick: fragt, ob installiert werden soll (ausserhalb des Installationsordners)
//                              bzw. zeigt den Rand (als installierte Kopie)
//   BorderInfo.exe /install    installieren oder aktualisieren
//   BorderInfo.exe /uninstall  entfernen
//   BorderInfo.exe /update     sofort nach einer neuen Version suchen
//   BorderInfo.exe hook        wird von Claude Code aufgerufen, liest ein Ereignis von stdin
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

[assembly: AssemblyTitle(Program.Name)]
[assembly: AssemblyVersion("1.0.0.0")]
// Muss zum Tag des GitHub-Releases passen (dort mit "v" davor), sonst stimmt die Update-Suche nicht
[assembly: AssemblyInformationalVersion("1.3.2")]

static class Program
{
    public const string Name = "Claude Border Info", ShortName = "Border Info";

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
            || a0 == "uninstall" || a0 == "/updated" || a0 == "/quiet" || a0 == "/test";
        if (asInstaller || (args.Length == 0 && !InInstallDir()))
            return Setup.Run(args);
        if (a0 == "/update") return CheckNow();

        bool first;
        using (new Mutex(true, @"Local\ClaudeRandWatcher", out first))
        {
            // Laeuft schon: dort das Menue oeffnen. So kommt man auch ohne Tastenkombination hin
            using (var open = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ClaudeRandMenu"))
            {
                if (!first) { open.Set(); return 0; }
                Application.EnableVisualStyles();
                Application.Run(new Watcher(open));
            }
        }
        Updater.Finish(); // erst jetzt ist Platz fuer die neue Version
        return 0;
    }

    /// Update-Suche von Hand, mit Rueckmeldung auch ohne neue Version
    static int CheckNow()
    {
        Application.EnableVisualStyles();
        try
        {
            Updater.Release r = Updater.Find();
            if (r != null) { Application.Run(new UpdatePopup(r)); Updater.Finish(); }
            else MessageBox.Show(L.T("upToDate") + "\n" + L.T("version", Updater.Pretty(Updater.Current)),
                Program.ShortName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        catch (Exception e)
        {
            MessageBox.Show(L.T("checkFailed") + "\n\n" + e.GetBaseException().Message,
                Program.ShortName, MessageBoxButtons.OK, MessageBoxIcon.Error);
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
    const int PreviewFor = 3;       // Vorschau aus den Einstellungen (Sekunden)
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
    readonly Stopwatch preview = new Stopwatch(); // laeuft nur waehrend der Vorschau
    readonly EventWaitHandle openMenu;
    readonly Hotkey hotkey;
    MenuForm menu;
    UpdatePopup popup;
    string offered; // schon gezeigte Version: nach "Jetzt nicht" erst beim naechsten Start wieder fragen
    string layout = "";
    int ticks;
    bool windowOpen;
    Color? shown;
    readonly Cloud cloud = new Cloud();

    public Watcher(EventWaitHandle open)
    {
        openMenu = open;
        hotkey = new Hotkey(ToggleMenu);
        hotkey.Set(Config.Current.mods, Config.Current.key);
        poll.Tick += delegate { try { Tick(); } catch { } };
        pulse.Tick += delegate { Pulse(); };
        poll.Start();
        update.Tick += delegate { update.Stop(); CheckForUpdate(); };
        update.Start();
        cloud.Start(Config.Current);
    }

    bool PopupOpen { get { return popup != null && !popup.IsDisposed; } }

    void ToggleMenu()
    {
        if (menu != null && !menu.IsDisposed) { menu.Close(); return; }
        menu = new MenuForm(hotkey, cloud, Offer, Preview);
        menu.PlaceAbove(popup);
        menu.Show();
        menu.Activate();
    }

    /// Zeigt den Rand kurz auf den gewaehlten Bildschirmen, auch wenn Claude gerade nicht laeuft
    void Preview()
    {
        preview.Restart();
        Show(Orange, true);
    }

    void Offer(Updater.Release r)
    {
        if (PopupOpen) { popup.Activate(); return; } // laedt vielleicht gerade herunter
        offered = r.Version;
        popup = new UpdatePopup(r);
        popup.PlaceAbove(menu);
        popup.Show();
    }

    protected override void ExitThreadCore()
    {
        poll.Stop();
        cloud.Stop();
        hotkey.Clear();
        base.ExitThreadCore();
    }

    /// Im Hintergrund, damit der Rand nicht stockt
    void CheckForUpdate()
    {
        if (PopupOpen)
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
            if (r != null && r.Version != offered && !PopupOpen) Offer(r);
        };
        w.RunWorkerAsync();
    }

    void Tick()
    {
        if (openMenu.WaitOne(0)) ToggleMenu();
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
        if (preview.Elapsed.TotalSeconds >= PreviewFor) preview.Reset();
        if (preview.IsRunning) color = Orange;
        else if (!windowOpen) color = null;
        Show(color, second);
    }

    Color? CurrentColor()
    {
        bool work = false, wait = false, done = false, error = false;
        // Gruen und Rot gelten nur bis zur naechsten Aufgabe, auch wenn die in der Cloud beginnt
        if (cloud.TakeNewTask())
            foreach (string f in Store.Files())
            {
                SessionState o = Store.Read(f);
                if (o != null && (o.Finished || o.Crashed)) Store.Delete(f);
            }
        var files = new List<string>(Store.Files());
        foreach (string f in new List<string>(known.Keys))
            if (!files.Contains(f)) known.Remove(f);
        foreach (string f in files)
        {
            SessionState s = Store.Read(f), before;
            if (s != null)
            {
                if (s.status == "work" && (!known.TryGetValue(f, out before) || before.status != "work"))
                    cloud.ClearFinished();
                known[f] = s;
            }
            else if (!known.TryGetValue(f, out s)) continue; // wird gerade geschrieben
            if (s.Crashed) error = true;
            else if (s.pending.Count > 0) wait = true;
            else if (s.status == "error") error = true;
            else if (s.status == "done") done = true;
            else if (s.status == "work") work = true;
        }
        foreach (string s in cloud.Current())
        {
            if (s == "wait") wait = true;
            else if (s == "error") error = true;
            else if (s == "done") done = true;
            else if (s == "work") work = true;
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

    /// Baut die Streifen neu, wenn sich die Bildschirme oder die Auswahl geaendert haben
    bool Layout()
    {
        List<Screen> screens = Screens.Active();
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

/// Welche Bildschirme den Rand zeigen
static class Screens
{
    /// Alle Bildschirme in fester Reihenfolge, nach der Nummer in \\.\DISPLAY1
    public static List<Screen> All()
    {
        var list = new List<Screen>(Screen.AllScreens);
        list.Sort(delegate(Screen a, Screen b)
        {
            int c = Number(a).CompareTo(Number(b));
            return c != 0 ? c : string.CompareOrdinal(a.DeviceName, b.DeviceName);
        });
        return list;
    }

    static int Number(Screen s)
    {
        int n;
        return int.TryParse(Regex.Match(s.DeviceName, @"[0-9]+\z").Value, out n) ? n : int.MaxValue;
    }

    static List<string> Split(string stored)
    {
        return new List<string>(stored.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries));
    }

    static List<string> Names(List<Screen> all) { return all.ConvertAll(s => s.DeviceName); }

    /// Die gewaehlten unter den angeschlossenen Bildschirmen.
    /// Ist keiner davon da, dann alle, damit keine Rueckfrage von Claude untergeht
    static List<string> Chosen(string stored, List<string> connected)
    {
        List<string> names = Split(stored), on = connected.FindAll(names.Contains);
        return on.Count == 0 ? new List<string>(connected) : on;
    }

    /// Setzt oder entfernt einen Haken und liefert die neue Auswahl fuer die Einstellungen.
    /// device leer: alle. Der letzte Haken bleibt, nicht angeschlossene Bildschirme bleiben gemerkt
    static string Toggle(string stored, List<string> connected, string device)
    {
        if (device == "") return "";
        List<string> on = Chosen(stored, connected);
        if (!connected.Contains(device) || (on.Count == 1 && on[0] == device)) return stored;
        if (!on.Remove(device)) on.Add(device);
        if (on.Count == connected.Count) return "";
        List<string> result = Split(stored).FindAll(n => !connected.Contains(n));
        result.AddRange(connected.FindAll(on.Contains));
        return string.Join(",", result.ToArray());
    }

    public static void Toggle(string device)
    {
        Config.Current.screen = Toggle(Config.Current.screen, Names(All()), device);
    }

    /// Diese Bildschirme zeigen den Rand
    public static List<Screen> Active()
    {
        List<Screen> all = All();
        List<string> on = Chosen(Config.Current.screen, Names(all));
        return all.FindAll(s => on.Contains(s.DeviceName));
    }

    /// Text auf dem Knopf: alle, "Bildschirm 2" oder "1, 3"
    public static string Text()
    {
        List<Screen> all = All();
        List<string> on = Chosen(Config.Current.screen, Names(all)), numbers = new List<string>();
        if (on.Count == all.Count) return L.T("allScreens");
        for (int i = 0; i < all.Count; i++)
            if (on.Contains(all[i].DeviceName)) numbers.Add((i + 1).ToString());
        return numbers.Count == 1 ? L.T("screenNo", numbers[0]) : string.Join(", ", numbers.ToArray());
    }
}

/// Empfaengt den Status von Cloud-Sitzungen. Die koennen den PC nicht direkt erreichen, deshalb
/// legen sie ihn in der eigenen Firebase-Datenbank des Nutzers ab (siehe cloud/border-info.py).
/// Den Zugriff schuetzt der geheime Kanalname, die Regeln stehen in cloud/firebase-rules.json
class Cloud
{
    class Entry { public string Id, Status; public DateTime Time; }

    public static string TestServer; // nur zum Testen gegen den Firebase-Emulator
    const int WorkMinutes = 30; // laufende Aufgaben melden sich etwa alle 10 Minuten
    const int WaitHours = 12;
    const int OldFinished = 45; // aelteres Gruen und Rot beim Verbinden nicht mehr zeigen (Sekunden)
    const int CleanHours = 24;  // aeltere Eintraege aus der Datenbank loeschen
    const int MaxClean = 20, MaxSessions = 200, MaxLine = 1 << 20;
    static readonly Regex channelRule = new Regex(@"^border-info-[0-9a-f]{32}\z");
    static readonly Regex idRule = new Regex(@"^[0-9a-f]{16}\z");
    static readonly Regex hostRule = new Regex(@"^[a-z0-9-]+\.(firebaseio\.com|[a-z0-9-]+\.firebasedatabase\.app)\z");

    readonly object gate = new object();
    readonly Dictionary<string, Entry> sessions = new Dictionary<string, Entry>();
    HttpWebRequest request;
    int run; // zaehlt hoch, damit ein alter Thread sich beendet
    DateTime cleared; // Gruen und Rot bis hierhin kommen nach einem Neuverbinden nicht wieder
    bool newTask, connected;
    string error = "";

    public static bool Valid(string channel) { return channel != null && channelRule.IsMatch(channel); }
    public static bool ValidHost(string host) { return host != null && hostRule.IsMatch(host); }

    /// Link fuer weitere PCs: enthaelt auch den geheimen Kanal
    public static string PcLink(string host, string channel) { return "https://" + host + "/" + channel; }

    public static string HostOf(string text) { string channel; return HostOf(text, out channel); }

    /// Aus dem Link der Datenbank den Servernamen holen, auch ohne https://, sonst null.
    /// channel ist nur bei einem Link fuer weitere PCs gesetzt, sonst leer
    public static string HostOf(string text, out string channel)
    {
        Uri u;
        channel = "";
        if (text == null) return null;
        text = text.Trim();
        if (text.IndexOf("://", StringComparison.Ordinal) < 0) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out u) || u.Scheme != "https") return null;
        if (!ValidHost(u.Host)) return null;
        string path = u.AbsolutePath.Trim('/');
        if (Valid(path)) channel = path;
        else if (path.StartsWith("border-info", StringComparison.Ordinal)) return null; // unvollstaendig kopiert
        return u.Host;
    }

    public static string NewChannel()
    {
        var b = new byte[16];
        using (var r = RandomNumberGenerator.Create()) r.GetBytes(b);
        return "border-info-" + BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
    }

    /// Setup-Skript fuer die Cloud-Umgebung. Ein Fehler darf dort den Start der Sitzung nicht verhindern
    public static string SetupScript(string host, string channel)
    {
        return "curl -fsSL https://raw.githubusercontent.com/" + Updater.Repo + "/v" + Updater.Current
            + "/cloud/border-info.py -o /tmp/border-info.py && python3 /tmp/border-info.py install "
            + host + " " + channel + " || true\n";
    }

    public void Start(Config c)
    {
        if (c.cloudOn && ValidHost(c.cloudHost) && Valid(c.cloud)) Start(c.cloudHost, c.cloud);
        else Stop();
    }

    public void Start(string host, string channel)
    {
        int mine = Stop();
        string url = (TestServer ?? "https://" + host) + "/" + channel;
        new Thread(delegate() { Listen(url, mine); }) { IsBackground = true }.Start();
    }

    public int Stop()
    {
        HttpWebRequest old;
        int mine;
        lock (gate)
        {
            mine = ++run;
            old = request;
            request = null;
            sessions.Clear();
            newTask = connected = false;
            error = "";
        }
        if (old != null) try { old.Abort(); } catch { }
        return mine;
    }

    /// Zustand der Verbindung fuer die Einstellungen
    public string Info
    {
        get
        {
            lock (gate)
                return connected ? L.T("cloudOk") : error == "" ? L.T("cloudWait") : L.T("cloudBad") + " " + error;
        }
    }

    public List<string> Current()
    {
        var list = new List<string>();
        lock (gate)
            foreach (string id in new List<string>(sessions.Keys))
            {
                Entry e = sessions[id];
                if (Expired(e)) sessions.Remove(id); else list.Add(e.Status);
            }
        return list;
    }

    /// Hat seit dem letzten Aufruf eine Aufgabe in der Cloud begonnen?
    public bool TakeNewTask()
    {
        lock (gate) { bool b = newTask; newTask = false; return b; }
    }

    public void ClearFinished() { ClearFinished(DateTime.UtcNow); }

    void ClearFinished(DateTime until)
    {
        lock (gate)
        {
            if (until > cleared) cleared = until;
            foreach (string id in new List<string>(sessions.Keys))
                if (Finished(sessions[id].Status)) sessions.Remove(id);
        }
    }

    static bool Finished(string status) { return status == "done" || status == "error"; }

    static bool Expired(Entry e)
    {
        TimeSpan age = DateTime.UtcNow - e.Time;
        return e.Status == "work" ? age.TotalMinutes > WorkMinutes
            : e.Status == "wait" && age.TotalHours > WaitHours;
    }

    static HttpWebRequest Request(string url)
    {
        ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
        var q = (HttpWebRequest)WebRequest.Create(url);
        q.UserAgent = "ClaudeRand";
        q.Timeout = 20000;
        return q;
    }

    void Listen(string url, int mine)
    {
        int pause = 5;
        while (true)
        {
            HttpWebRequest q = null;
            string problem = "";
            try
            {
                q = Request(url + ".json");
                q.Accept = "text/event-stream";
                q.ReadWriteTimeout = 120000; // Firebase meldet sich auch ohne Neues etwa alle 30 Sekunden
                lock (gate) { if (run != mine) return; request = q; }
                using (WebResponse a = q.GetResponse())
                using (var r = new StreamReader(a.GetResponseStream(), Encoding.UTF8))
                {
                    // Eine falsch gehende PC-Uhr darf den Status nicht veralten lassen
                    DateTime server;
                    TimeSpan skew = DateTime.TryParse(a.Headers["Date"], CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out server)
                        ? DateTime.UtcNow - server : TimeSpan.Zero;
                    string line, name = "";
                    while ((line = r.ReadLine()) != null)
                    {
                        if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line.Substring(7);
                        if (!line.StartsWith("data: ", StringComparison.Ordinal) || name == "keep-alive") continue;
                        // Alles andere, z. B. entzogener Zugriff: neu verbinden und den ganzen Stand holen
                        if (name != "put" || line.Length > MaxLine) break;
                        List<Entry> old = Receive(line.Substring(6), skew, mine);
                        if (old == null) break;
                        pause = 5;
                        lock (gate) { if (run != mine) return; connected = true; error = ""; }
                        if (old.Count > 0) Clean(url, old);
                    }
                }
            }
            catch (Exception e) { problem = e.GetBaseException().Message; }
            finally { if (q != null) try { q.Abort(); } catch { } }
            lock (gate)
            {
                if (run != mine) return;
                connected = false;
                error = problem;
            }
            Thread.Sleep(pause * 1000);
            pause = Math.Min(pause * 2, 300);
        }
    }

    /// Uebernimmt eine Aenderung und gibt laengst veraltete Eintraege zurueck. null: nicht verstanden.
    /// Es zaehlt nur, was genau passt
    List<Entry> Receive(string text, TimeSpan skew, int mine)
    {
        var m = Store.Json().DeserializeObject(text) as Dictionary<string, object>;
        object p, data;
        if (m == null || !m.TryGetValue("path", out p) || !m.TryGetValue("data", out data) || !(p is string)) return null;
        string path = (string)p;
        var stale = new List<Entry>();
        if (path != "/")
        {
            string id = path.Substring(1);
            if (!idRule.IsMatch(id)) return null;
            Entry e = Parse(id, data, skew);
            lock (gate)
            {
                if (run != mine) return stale;
                if (e == null) sessions.Remove(id); else Apply(e);
            }
            return stale;
        }
        // Ganzer Stand, kommt bei jedem Verbinden
        var all = new List<Entry>();
        var d = data as Dictionary<string, object>;
        if (d != null)
            foreach (var x in d)
            {
                Entry e = idRule.IsMatch(x.Key) ? Parse(x.Key, x.Value, skew) : null;
                if (e == null) continue;
                all.Add(e);
                if ((DateTime.UtcNow - e.Time).TotalHours > CleanHours && stale.Count < MaxClean) stale.Add(e);
            }
        all.Sort((x, y) => x.Time.CompareTo(y.Time));
        lock (gate)
        {
            if (run != mine) return stale;
            foreach (string id in new List<string>(sessions.Keys))
                if (!all.Exists(x => x.Id == id)) sessions.Remove(id);
            foreach (Entry e in all) Apply(e);
        }
        return stale;
    }

    static Entry Parse(string id, object data, TimeSpan skew)
    {
        var d = data as Dictionary<string, object>;
        object s, t;
        if (d == null || !d.TryGetValue("s", out s) || !d.TryGetValue("t", out t)) return null;
        string status = s as string;
        if (status != "work" && status != "wait" && !Finished(status)) return null;
        try
        {
            return new Entry { Id = id, Status = status, Time = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                .AddMilliseconds(Convert.ToInt64(t)) + skew };
        }
        catch { return null; }
    }

    /// Nur innerhalb von lock (gate) aufrufen
    void Apply(Entry e)
    {
        Entry old;
        sessions.TryGetValue(e.Id, out old);
        if (Expired(e) || (Finished(e.Status)
            && (e.Time <= cleared || (DateTime.UtcNow - e.Time).TotalSeconds > OldFinished)))
        {
            sessions.Remove(e.Id);
            return;
        }
        if (old == null && sessions.Count >= MaxSessions) return;
        if (e.Status == "work" && (old == null || Finished(old.Status)))
        {
            ClearFinished(e.Time);
            newTask = true;
        }
        sessions[e.Id] = e;
    }

    /// Damit die Datenbank nicht mit alten Sitzungen volllaeuft
    static void Clean(string url, List<Entry> old)
    {
        ThreadPool.QueueUserWorkItem(delegate
        {
            foreach (Entry e in old)
                try
                {
                    HttpWebRequest q = Request(url + "/" + e.Id + ".json?print=silent");
                    q.Method = "DELETE";
                    using (q.GetResponse()) { }
                }
                catch { return; } // beim naechsten Verbinden wieder
        });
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

    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, int mods, int key);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr LoadImage(IntPtr module, IntPtr name, int type, int w, int h, int flags);

    /// Symbol der Exe in der passenden Groesse; der C#-Compiler legt es unter der Nummer 32512 ab
    public static IntPtr LoadAppIcon(Size size)
    {
        return LoadImage(GetModuleHandle(null), (IntPtr)32512, 1, size.Width, size.Height, 0);
    }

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
    public const string Repo = "Yannickfa/Claude-Border-Info";
    public const string Asset = "BorderInfo.exe";
    // So hiess die Datei bis 1.2.2. Diese Versionen finden Updates nur unter dem alten Namen,
    // deshalb haengt build.yml jedem Release dieselbe Datei auch so an
    public const string LegacyAsset = "ClaudeRand.exe";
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
        if (list == null) throw new Exception(L.T("badReply"));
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

    static string Target
    {
        get
        {
            string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".claude-rand", Asset);
            return File.Exists(installed) ? installed : Application.ExecutablePath;
        }
    }

    static string OldFile(string exe) { return Path.ChangeExtension(exe, ".old.exe"); }

    static byte[] pending; // fertig heruntergeladen und geprueft

    /// Laedt die neue Version und prueft sie. Eingesetzt wird sie erst in Finish
    public static void Download(Release r)
    {
        byte[] data = Fetch(r.Url);
        string hash;
        using (var sha = SHA256.Create())
            hash = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "");
        if (!string.Equals(hash, r.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new Exception(L.T("badHash"));
        pending = data;
    }

    /// Ersetzt die installierte Datei und passt noch 30 Sekunden auf: Wird die neue Version
    /// blockiert oder geloescht, kommt die alte zurueck. Laeuft nach dem Ende aller Fenster.
    public static void Finish()
    {
        if (pending == null) return;
        string exe = Target, old = OldFile(exe);
        bool moved = false;
        try
        {
            File.Delete(old);
            // Eine laufende Datei laesst sich nicht ueberschreiben, aber umbenennen
            Setup.Retry(delegate { File.Move(exe, old); });
            moved = true;
            File.WriteAllBytes(exe, pending);
            int me = Process.GetCurrentProcess().Id;
            using (Process p = Process.Start(new ProcessStartInfo(exe, "/updated " + me) { UseShellExecute = false }))
                for (int i = 0; i < 100; i++)
                {
                    Thread.Sleep(300);
                    if (!File.Exists(exe) || (p.HasExited && p.ExitCode != 0)) throw new Exception(L.T("blocked"));
                }
            if (!Setup.Running(exe)) throw new Exception(L.T("blocked"));
        }
        catch (Exception e)
        {
            var w = e as Win32Exception; // 5 = Zugriff verweigert, 225 = Virenscanner
            string text = w != null && (w.NativeErrorCode == 5 || w.NativeErrorCode == 225)
                ? L.T("blocked") : e.GetBaseException().Message;
            try
            {
                if (moved)
                {
                    Setup.Stop(exe, 0);
                    Setup.Retry(delegate { File.Delete(exe); File.Move(old, exe); });
                }
                if (!Setup.Running(exe)) Process.Start("explorer.exe", "\"" + exe + "\"");
            }
            catch (Exception x) { text += "\n" + x.GetBaseException().Message; }
            MessageBox.Show(L.T("updateFailed") + "\n\n" + text, Program.ShortName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// Raeumt die alte Datei des letzten Updates weg
    public static void Clean()
    {
        string exe = Application.ExecutablePath;
        try { File.Delete(OldFile(exe)); } catch { }
        if (!string.Equals(Path.GetFileName(exe), Asset, StringComparison.OrdinalIgnoreCase)) return;
        // Offene Claude-Sitzungen rufen nach dem Umstieg noch die alte Datei auf: einen Tag behalten
        string legacy = Path.Combine(Path.GetDirectoryName(exe), LegacyAsset);
        try
        {
            if (File.GetLastWriteTimeUtc(legacy) > DateTime.UtcNow.AddDays(-1)) return;
            File.Delete(OldFile(legacy));
            File.Delete(legacy);
        }
        catch { } // beim naechsten Start wieder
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
                if (m.Length > MaxBytes) throw new Exception(L.T("badReply"));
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
    public bool OrangeHover; // heller Knopf, der unter der Maus orange wird
    protected bool hover;
    bool down;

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
        bool orange = OrangeHover && lit;
        if (orange) { fill = down ? Theme.ClayDark : Theme.Clay; text = Color.White; }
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
            if (focus || !(main || orange))
                using (var pen = new Pen(focus ? Theme.Ink : Theme.Line, focus ? 2 : 1)) g.DrawPath(pen, path);
        }
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
}

/// Einstellungen des Nutzers, liegen neben dem Programm
class Config
{
    public string language = "auto"; // auto oder ein Kuerzel aus L.Codes
    public int mods = Hotkey.Alt;
    public int key = (int)Keys.C;
    public string screen = ""; // Geraetenamen der Bildschirme mit dem Rand, mit Komma getrennt, leer: alle
    public string cloud = "";   // geheimer Kanal, bleibt beim Ausschalten erhalten
    public string cloudHost = ""; // Firebase-Datenbank des Nutzers
    public bool cloudOn;

    static readonly string FilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.json");
    static Config current;

    [ScriptIgnore]
    public static Config Current { get { return current ?? (current = Load()); } }

    static Config Load()
    {
        Config c = null;
        try { c = Store.Json().Deserialize<Config>(File.ReadAllText(FilePath)); } catch { }
        if (c == null) c = new Config();
        if (Array.IndexOf(L.Codes, c.language) < 0) c.language = "auto";
        if (!Hotkey.Valid(c.mods, (Keys)c.key)) { c.mods = Hotkey.Alt; c.key = (int)Keys.C; }
        if (c.screen == null) c.screen = "";
        if (!Cloud.Valid(c.cloud)) { c.cloud = ""; c.cloudOn = false; }
        if (!Cloud.ValidHost(c.cloudHost)) { c.cloudHost = ""; c.cloudOn = false; }
        return c;
    }

    public void Save()
    {
        File.WriteAllText(FilePath, Store.Json().Serialize(this), new UTF8Encoding(false));
    }
}

/// Texte von Menue und Update-Fenster
static class L
{
    public static readonly string[] Codes = { "de", "en", "fr", "it", "es" };
    public static readonly string[] Names = { "Deutsch", "English", "Français", "Italiano", "Español" };

    static readonly Dictionary<string, string[]> texts = new Dictionary<string, string[]>
    {
        { "updateTitle", new[] { "Neues Update verfügbar", "New update available", "Nouvelle mise à jour disponible", "Nuovo aggiornamento disponibile", "Nueva actualización disponible" } },
        { "newVersion", new[] { "Neue Version: {0}", "New version: {0}", "Nouvelle version : {0}", "Nuova versione: {0}", "Nueva versión: {0}" } },
        { "installed", new[] { "Installiert: {0}", "Installed: {0}", "Installée : {0}", "Installata: {0}", "Instalada: {0}" } },
        { "install", new[] { "Installieren", "Install", "Installer", "Installa", "Instalar" } },
        { "later", new[] { "Jetzt nicht", "Not now", "Pas maintenant", "Non ora", "Ahora no" } },
        { "loading", new[] { "Version {0} wird heruntergeladen …", "Downloading version {0} …", "Téléchargement de la version {0} …", "Download della versione {0} …", "Descargando la versión {0} …" } },
        { "updateFailed", new[] { "Das Update hat nicht geklappt:", "The update failed:", "La mise à jour a échoué :", "Aggiornamento non riuscito:", "La actualización ha fallado:" } },
        { "retry", new[] { "Nochmal", "Try again", "Réessayer", "Riprova", "Reintentar" } },
        { "blocked", new[] { "Windows oder ein Virenscanner hat die neue Version blockiert. Die alte bleibt.", "Windows or a virus scanner blocked the new version. The old one stays.", "Windows ou un antivirus a bloqué la nouvelle version. L'ancienne reste.", "Windows o un antivirus ha bloccato la nuova versione. Resta la vecchia.", "Windows o un antivirus bloqueó la versión nueva. Se mantiene la anterior." } },
        { "updated", new[] { "Claude Border Info ist jetzt auf Version {0}.", "Claude Border Info is now on version {0}.", "Claude Border Info est maintenant en version {0}.", "Claude Border Info è ora alla versione {0}.", "Claude Border Info está ahora en la versión {0}." } },
        { "badHash", new[] { "Die Prüfsumme stimmt nicht.", "The checksum does not match.", "La somme de contrôle ne correspond pas.", "Il checksum non corrisponde.", "La suma de comprobación no coincide." } },
        { "badReply", new[] { "Unerwartete Antwort von GitHub.", "Unexpected reply from GitHub.", "Réponse inattendue de GitHub.", "Risposta inattesa da GitHub.", "Respuesta inesperada de GitHub." } },
        { "menu", new[] { "Menü", "Menu", "Menu", "Menu", "Menú" } },
        { "version", new[] { "Version {0}", "Version {0}", "Version {0}", "Versione {0}", "Versión {0}" } },
        { "check", new[] { "Nach Updates suchen", "Check for updates", "Rechercher des mises à jour", "Cerca aggiornamenti", "Buscar actualizaciones" } },
        { "checking", new[] { "Suche nach Updates …", "Checking for updates …", "Recherche de mises à jour …", "Ricerca di aggiornamenti …", "Buscando actualizaciones …" } },
        { "upToDate", new[] { "Border Info ist aktuell.", "Border Info is up to date.", "Border Info est à jour.", "Border Info è aggiornato.", "Border Info está actualizado." } },
        { "checkFailed", new[] { "Die Suche hat nicht geklappt:", "The check failed:", "La recherche a échoué :", "Ricerca non riuscita:", "La búsqueda ha fallado:" } },
        { "settings", new[] { "Einstellungen", "Settings", "Paramètres", "Impostazioni", "Ajustes" } },
        { "back", new[] { "Zurück", "Back", "Retour", "Indietro", "Atrás" } },
        { "language", new[] { "Sprache", "Language", "Langue", "Lingua", "Idioma" } },
        { "auto", new[] { "Wie Windows", "Same as Windows", "Comme Windows", "Come Windows", "Como Windows" } },
        { "hotkey", new[] { "Tastenkombination", "Keyboard shortcut", "Raccourci clavier", "Scorciatoia", "Atajo de teclado" } },
        { "press", new[] { "Tasten drücken …", "Press keys …", "Appuyez …", "Premi i tasti …", "Pulsa las teclas …" } },
        { "keyRule", new[] { "Alt oder Strg+Umschalt mit Buchstabe, Zahl oder F-Taste. Esc bricht ab.\nKeine Reaktion? Dann ist sie schon belegt.", "Alt or Ctrl+Shift with a letter, number or F key. Esc cancels.\nNo reaction? Then it is already in use.", "Alt ou Ctrl+Maj avec une lettre, un chiffre ou une touche F. Échap annule.\nAucune réaction ? Il est déjà utilisé.", "Alt o Ctrl+Maiusc con una lettera, un numero o un tasto F. Esc annulla.\nNessuna reazione? È già in uso.", "Alt o Ctrl+Mayús con una letra, un número o una tecla F. Esc cancela.\n¿No reacciona? Ya está en uso." } },
        { "keyTaken", new[] { "{0} benutzt schon ein anderes Programm.", "{0} is already used by another program.", "{0} est déjà utilisé par un autre programme.", "{0} è già usata da un altro programma.", "{0} ya lo usa otro programa." } },
        { "saveFailed", new[] { "Speichern hat nicht geklappt:", "Saving failed:", "L'enregistrement a échoué :", "Salvataggio non riuscito:", "No se pudo guardar:" } },
        { "screen", new[] { "Bildschirm", "Screen", "Écran", "Schermo", "Pantalla" } },
        { "allScreens", new[] { "Alle Bildschirme", "All screens", "Tous les écrans", "Tutti gli schermi", "Todas las pantallas" } },
        { "screenNo", new[] { "Bildschirm {0}", "Screen {0}", "Écran {0}", "Schermo {0}", "Pantalla {0}" } },
        { "preview", new[] { "Vorschau", "Preview", "Aperçu", "Anteprima", "Vista previa" } },
        { "autostart", new[] { "Autostart", "Start with Windows", "Démarrage auto", "Avvio automatico", "Inicio automático" } },
        { "cloud", new[] { "Cloud-Sitzungen", "Cloud sessions", "Sessions cloud", "Sessioni cloud", "Sesiones en la nube" } },
        { "on", new[] { "An", "On", "Activé", "Attivo", "Activado" } },
        { "off", new[] { "Aus", "Off", "Désactivé", "Disattivo", "Desactivado" } },
        { "turnOn", new[] { "Einschalten", "Turn on", "Activer", "Attiva", "Activar" } },
        { "turnOff", new[] { "Ausschalten", "Turn off", "Désactiver", "Disattiva", "Desactivar" } },
        { "copySetup", new[] { "Skript kopieren", "Copy script", "Copier le script", "Copia script", "Copiar script" } },
        { "setupCopied", new[] { "Skript kopiert. In der Cloud-Umgebung ganz unten einfügen und diese Adresse erlauben:\n{0}", "Script copied. Paste it at the very end in the cloud environment and allow this address:\n{0}", "Script copié. Collez-le tout en bas dans l'environnement cloud et autorisez cette adresse :\n{0}", "Script copiato. Incollalo in fondo nell'ambiente cloud e consenti questo indirizzo:\n{0}", "Script copiado. Pégalo al final en el entorno en la nube y permite esta dirección:\n{0}" } },
        { "needDatabase", new[] { "Füge zuerst unten den Link deiner Firebase-Datenbank ein. Anleitung: GitHub-Logo.", "First paste the link of your Firebase database below. Guide: GitHub logo.", "Collez d'abord ci-dessous le lien de votre base Firebase. Guide : logo GitHub.", "Incolla prima qui sotto il link del tuo database Firebase. Guida: logo GitHub.", "Pega primero abajo el enlace de tu base de datos Firebase. Guía: logo de GitHub." } },
        { "link", new[] { "Link der Firebase-Datenbank", "Firebase database link", "Lien de la base Firebase", "Link del database Firebase", "Enlace de la base de datos Firebase" } },
        { "save", new[] { "Speichern", "Save", "Enregistrer", "Salva", "Guardar" } },
        { "saved", new[] { "Gespeichert.", "Saved.", "Enregistré.", "Salvato.", "Guardado." } },
        { "linkChanged", new[] { "Gespeichert. Kopiere jetzt das Setup-Skript neu und erlaube die neue Adresse in der Cloud-Umgebung.", "Saved. Now copy the setup script again and allow the new address in the cloud environment.", "Enregistré. Recopiez le script et autorisez la nouvelle adresse dans l'environnement cloud.", "Salvato. Copia di nuovo lo script e consenti il nuovo indirizzo nell'ambiente cloud.", "Guardado. Copia de nuevo el script y permite la nueva dirección en el entorno en la nube." } },
        { "copyLink", new[] { "Link für anderen PC", "Link for another PC", "Lien pour un autre PC", "Link per un altro PC", "Enlace para otro PC" } },
        { "linkCopied", new[] { "Link kopiert. Am anderen PC hier einfügen und speichern. Er ist geheim, also nicht veröffentlichen.", "Link copied. Paste and save it here on the other PC. It is secret, so do not publish it.", "Lien copié. Collez-le ici sur l'autre PC et enregistrez. Il est secret, ne le publiez pas.", "Link copiato. Incollalo qui sull'altro PC e salva. È segreto, non pubblicarlo.", "Enlace copiado. Pégalo aquí en el otro PC y guarda. Es secreto, no lo publiques." } },
        { "pcLinked", new[] { "Gespeichert und eingeschaltet. Dieser PC zeigt jetzt dieselben Cloud-Sitzungen.", "Saved and turned on. This PC now shows the same cloud sessions.", "Enregistré et activé. Ce PC affiche maintenant les mêmes sessions cloud.", "Salvato e attivato. Questo PC mostra ora le stesse sessioni cloud.", "Guardado y activado. Este PC muestra ahora las mismas sesiones en la nube." } },
        { "linkBad", new[] { "Das ist kein Link einer Realtime Database. Er endet auf .firebasedatabase.app oder .firebaseio.com.", "This is not a Realtime Database link. It ends in .firebasedatabase.app or .firebaseio.com.", "Ce n'est pas un lien Realtime Database. Il finit par .firebasedatabase.app ou .firebaseio.com.", "Non è un link di Realtime Database. Finisce con .firebasedatabase.app o .firebaseio.com.", "No es un enlace de Realtime Database. Termina en .firebasedatabase.app o .firebaseio.com." } },
        { "cloudOk", new[] { "Cloud: verbunden", "Cloud: connected", "Cloud : connecté", "Cloud: connesso", "Nube: conectado" } },
        { "cloudWait", new[] { "Cloud: verbindet …", "Cloud: connecting …", "Cloud : connexion …", "Cloud: connessione …", "Nube: conectando …" } },
        { "cloudBad", new[] { "Cloud: keine Verbindung.", "Cloud: no connection.", "Cloud : pas de connexion.", "Cloud: nessuna connessione.", "Nube: sin conexión." } },
        { "copyFailed", new[] { "Kopieren hat nicht geklappt:", "Copying failed:", "La copie a échoué :", "Copia non riuscita:", "No se pudo copiar:" } },
        { "ctrl", new[] { "Strg", "Ctrl", "Ctrl", "Ctrl", "Ctrl" } },
        { "shift", new[] { "Umschalt", "Shift", "Maj", "Maiusc", "Mayús" } }
    };

    static int Index
    {
        get
        {
            string c = Config.Current.language;
            if (c == "auto") c = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            int i = Array.IndexOf(Codes, c);
            return i < 0 ? 1 : i; // unbekannte Sprache: Englisch
        }
    }

    public static string T(string key) { return texts[key][Index]; }
    public static string T(string key, string value) { return string.Format(T(key), value); }
}

/// Tastenkombination, die in ganz Windows gilt
class Hotkey : NativeWindow
{
    public const int Alt = 1, Ctrl = 2, Shift = 4; // Werte von RegisterHotKey
    readonly Action pressed;

    public Hotkey(Action onPressed)
    {
        pressed = onPressed;
        CreateHandle(new CreateParams());
    }

    /// false, wenn ein anderes Programm die Kombination schon hat
    public bool Set(int mods, int key)
    {
        Clear();
        return Native.RegisterHotKey(Handle, 1, mods | 0x4000, key); // MOD_NOREPEAT
    }

    public void Clear() { Native.UnregisterHotKey(Handle, 1); }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x312) pressed(); // WM_HOTKEY
        else base.WndProc(ref m);
    }

    /// Nur Kombinationen, die nichts Wichtiges wegnehmen (Strg+C, AltGr-Zeichen wie @, Alt+F4)
    public static bool Valid(int mods, Keys k)
    {
        bool key = (k >= Keys.A && k <= Keys.Z) || (k >= Keys.D0 && k <= Keys.D9) || (k >= Keys.F1 && k <= Keys.F12);
        bool mod = mods == Alt || mods == (Alt | Shift) || mods == (Ctrl | Shift);
        return key && mod && !(mods == Alt && k == Keys.F4);
    }

    public static string Name(int mods, int key)
    {
        string s = ((Keys)key).ToString();
        if (key >= (int)Keys.D0 && key <= (int)Keys.D9) s = s.Substring(1);
        return ((mods & Ctrl) != 0 ? L.T("ctrl") + " + " : "") + ((mods & Alt) != 0 ? "Alt + " : "")
            + ((mods & Shift) != 0 ? L.T("shift") + " + " : "") + s;
    }
}

/// Das Logo aus der Exe (icon.ico, siehe build.ps1) fuer Taskleiste und Titelleiste
static class AppIcon
{
    public static readonly IntPtr Big = Native.LoadAppIcon(SystemInformation.IconSize);
    public static readonly IntPtr Small = Native.LoadAppIcon(SystemInformation.SmallIconSize);
}

/// Gemeinsames Aussehen von Menue und Update-Fenster: unten rechts, Claude-Farben, hell oder dunkel
class ClaudeForm : Form
{
    readonly float scale;
    protected readonly Label title = new Label(), info = new Label();

    protected ClaudeForm(int width, int height)
    {
        using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
        Text = Program.ShortName;
        AutoScaleMode = AutoScaleMode.None;
        Font = new Font("Segoe UI", 9.5f);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        if (AppIcon.Big != IntPtr.Zero) Icon = Icon.FromHandle(AppIcon.Big); else ShowIcon = false;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(Px(width), Px(height));
        title.Font = new Font("Georgia", 14f);
        title.Bounds = Box(16, 14, width - 32, 28);
        info.Bounds = Box(16, 46, width - 32, 58);
        Controls.Add(title);
        Controls.Add(info);
    }

    int Px(int v) { return (int)(v * scale); }
    protected Rectangle Box(int x, int y, int w, int h) { return new Rectangle(Px(x), Px(y), Px(w), Px(h)); }

    /// Unten rechts, oder ueber einem Fenster, das dort schon offen ist
    public void PlaceAbove(Form other)
    {
        Rectangle area = Screen.PrimaryScreen.WorkingArea;
        int bottom = other != null && !other.IsDisposed && other.Visible ? other.Top - Px(12) : area.Bottom - Px(24);
        Location = new Point(area.Right - Width - Px(24), bottom - Height);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams p = base.CreateParams;
            p.ExStyle |= 0x8; // TOPMOST
            return p;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyTheme();
    }

    protected override void WndProc(ref Message m)
    {
        // WM_SETICON: Forms wuerde das kleine Symbol aus dem grossen herunterrechnen, das wird unscharf
        if (m.Msg == 0x80 && m.LParam != IntPtr.Zero && m.WParam == IntPtr.Zero && AppIcon.Small != IntPtr.Zero) m.LParam = AppIcon.Small;
        base.WndProc(ref m);
        if (m.Msg == 0x1A) ApplyTheme(); // WM_SETTINGCHANGE: Hell/Dunkel wurde umgestellt
    }

    /// Hoehe aendern, die untere Kante bleibt stehen
    protected void SetHeight(int height)
    {
        int bottom = Bottom;
        ClientSize = new Size(ClientSize.Width, Px(height));
        Top = bottom - Height;
    }

    protected virtual void ApplyTheme()
    {
        Theme.Load();
        BackColor = Theme.Back;
        ForeColor = Theme.Ink;
        info.ForeColor = Theme.Gray;
        Native.CaptionColor(Handle, Theme.Back, Theme.Ink, Theme.Dark);
        Invalidate(true);
    }
}

/// Das GitHub-Logo als Knopf
class LogoButton : ClaudeButton
{
    // Offizielles Logo (Octicons, 16 x 16), nur M, C, c und z
    const string Mark = "M8 0C3.58 0 0 3.58 0 8c0 3.54 2.29 6.53 5.47 7.59.4.07.55-.17.55-.38 0-.19-.01-.82-.01-1.49"
        + "-2.01.37-2.53-.49-2.69-.94-.09-.23-.48-.94-.82-1.13-.28-.15-.68-.52-.01-.53.63-.01 1.08.58 1.23.82"
        + ".72 1.21 1.87.87 2.33.66.07-.52.28-.87.51-1.07-1.78-.2-3.64-.89-3.64-3.95 0-.87.31-1.59.82-2.15"
        + "-.08-.2-.36-1.02.08-2.12 0 0 .67-.21 2.2.82.64-.18 1.32-.27 2-.27.68 0 1.36.09 2 .27"
        + " 1.53-1.04 2.2-.82 2.2-.82.44 1.1.16 1.92.08 2.12.51.56.82 1.27.82 2.15 0 3.07-1.87 3.75-3.65 3.95"
        + ".29.25.54.73.54 1.48 0 1.07-.01 1.93-.01 2.2 0 .21.15.46.55.38C13.71 14.53 16 11.54 16 8c0-4.42-3.58-8-8-8z";

    public LogoButton() : base(false) { AccessibleName = "GitHub"; }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(Theme.Back);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float size = Math.Min(Width, Height) * 0.8f;
        if (Focused && ShowFocusCues)
            using (var pen = new Pen(Theme.Ink, 2)) g.DrawRectangle(pen, 1, 1, Width - 3, Height - 3);
        using (GraphicsPath path = Shape())
        using (var brush = new SolidBrush(hover ? Theme.Clay : Theme.Ink))
        {
            g.TranslateTransform((Width - size) / 2, (Height - size) / 2);
            g.ScaleTransform(size / 16, size / 16);
            g.FillPath(brush, path);
        }
    }

    static GraphicsPath Shape()
    {
        var path = new GraphicsPath();
        PointF at = PointF.Empty;
        foreach (Match part in Regex.Matches(Mark, @"([MCc])([^MCcz]*)"))
        {
            var n = new List<float>();
            foreach (Match m in Regex.Matches(part.Groups[2].Value, @"-?(\d+\.?\d*|\.\d+)"))
                n.Add(float.Parse(m.Value, CultureInfo.InvariantCulture));
            if (part.Groups[1].Value == "M") { at = new PointF(n[0], n[1]); continue; }
            bool rel = part.Groups[1].Value == "c";
            for (int i = 0; i + 5 < n.Count; i += 6)
            {
                float x = rel ? at.X : 0, y = rel ? at.Y : 0;
                var end = new PointF(x + n[i + 4], y + n[i + 5]);
                path.AddBezier(at, new PointF(x + n[i], y + n[i + 1]), new PointF(x + n[i + 2], y + n[i + 3]), end);
                at = end;
            }
        }
        path.CloseFigure();
        return path;
    }
}

/// Das Menue: Updates suchen, GitHub, Einstellungen
class MenuForm : ClaudeForm
{
    readonly Hotkey hotkey;
    readonly Cloud cloud;
    readonly Action<Updater.Release> found;
    readonly Action showPreview;
    readonly Label languageLabel = new Label(), hotkeyLabel = new Label(), screenLabel = new Label(), autostartLabel = new Label(), cloudLabel = new Label(), linkLabel = new Label(), hint = new Label();
    readonly TextBox link = new TextBox { BorderStyle = BorderStyle.FixedSingle, MaxLength = 300 };
    readonly ClaudeButton check = new ClaudeButton(true), settings = new ClaudeButton(false),
        language = new ClaudeButton(false), keys = new ClaudeButton(false), screen = new ClaudeButton(false), preview = new ClaudeButton(false), autostart = new ClaudeButton(false), cloudButton = new ClaudeButton(false), saveLink = new ClaudeButton(false), back = new ClaudeButton(false);
    readonly LogoButton logo = new LogoButton();
    string status = "", problem = ""; // problem: Meldung in den Einstellungen
    readonly System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer { Interval = 1000 };
    bool inSettings, checking, recording, closing;

    public MenuForm(Hotkey h, Cloud c, Action<Updater.Release> onFound, Action onPreview) : base(370, 240)
    {
        hotkey = h;
        cloud = c;
        found = onFound;
        showPreview = onPreview;
        check.Bounds = Box(16, 122, 338, 36);
        languageLabel.Bounds = Box(16, 52, 150, 32);
        language.Bounds = Box(170, 52, 184, 32);
        hotkeyLabel.Bounds = Box(16, 92, 150, 32);
        keys.Bounds = Box(170, 92, 184, 32);
        screenLabel.Bounds = Box(16, 132, 88, 32);
        screen.Bounds = Box(106, 132, 138, 32);
        preview.Bounds = Box(250, 132, 104, 32);
        autostartLabel.Bounds = Box(16, 172, 150, 32);
        autostart.Bounds = Box(170, 172, 184, 32);
        cloudLabel.Bounds = Box(16, 212, 150, 32);
        cloudButton.Bounds = Box(170, 212, 184, 32);
        linkLabel.Bounds = Box(16, 250, 338, 24);
        link.Bounds = Box(16, 279, 226, 26);
        saveLink.Bounds = Box(250, 276, 104, 32);
        hint.Bounds = Box(16, 316, 338, 58);
        language.OrangeHover = keys.OrangeHover = screen.OrangeHover = preview.OrangeHover = autostart.OrangeHover = cloudButton.OrangeHover = saveLink.OrangeHover = back.OrangeHover = settings.OrangeHover = true;
        languageLabel.TextAlign = hotkeyLabel.TextAlign = screenLabel.TextAlign = autostartLabel.TextAlign = cloudLabel.TextAlign = linkLabel.TextAlign = ContentAlignment.MiddleLeft;

        check.Click += delegate { Check(); };
        logo.Click += delegate { OpenGitHub(); };
        settings.Click += delegate { Switch(true); };
        back.Click += delegate { Switch(false); };
        language.Click += delegate { ChooseLanguage(); };
        keys.Click += delegate { if (recording) StopRecording(); else Record(); };
        screen.Click += delegate { ChooseScreen(); };
        preview.Click += delegate { if (recording) StopRecording(); showPreview(); };
        autostart.Click += delegate { ToggleAutostart(); };
        cloudButton.Click += delegate { ChooseCloud(); };
        saveLink.Click += delegate { SaveLink(); };
        link.Enter += delegate { if (recording) StopRecording(); };
        Controls.AddRange(new Control[] { check, languageLabel, language, hotkeyLabel, keys, screenLabel, screen, preview, autostartLabel, autostart, cloudLabel, cloudButton,
            linkLabel, link, saveLink, hint, logo, settings, back });
        refresh.Tick += delegate { if (inSettings) Fill(); }; // Verbindung zur Cloud
        refresh.Start();
        Switch(false);
    }

    void Switch(bool toSettings)
    {
        if (recording) StopRecording();
        inSettings = toSettings;
        problem = "";
        // Nur hier fuellen, damit Getipptes nicht verloren geht
        link.Text = Config.Current.cloudHost == "" ? "" : "https://" + Config.Current.cloudHost;
        SetHeight(inSettings ? 424 : 240);
        int bottom = inSettings ? 378 : 194;
        logo.Bounds = Box(16, bottom, 32, 32);
        settings.Bounds = back.Bounds = Box(214, bottom, 140, 32);
        info.Visible = check.Visible = settings.Visible = !inSettings;
        languageLabel.Visible = language.Visible = hotkeyLabel.Visible = keys.Visible = screenLabel.Visible = screen.Visible = preview.Visible = autostartLabel.Visible = autostart.Visible = cloudLabel.Visible = cloudButton.Visible
            = linkLabel.Visible = link.Visible = saveLink.Visible = hint.Visible = back.Visible = inSettings;
        ActiveControl = inSettings ? back : check;
        Fill();
    }

    /// Alle Texte setzen, auch nach einem Sprachwechsel
    void Fill()
    {
        title.Text = L.T(inSettings ? "settings" : "menu");
        info.Text = L.T("version", Updater.Pretty(Updater.Current)) + "\n" + status;
        check.Text = L.T(checking ? "checking" : "check");
        check.Enabled = !checking;
        settings.Text = L.T("settings");
        back.Text = L.T("back");
        languageLabel.Text = L.T("language");
        int i = Array.IndexOf(L.Codes, Config.Current.language);
        language.Text = i < 0 ? L.T("auto") : L.Names[i];
        hotkeyLabel.Text = L.T("hotkey");
        keys.Text = recording ? L.T("press") : Hotkey.Name(Config.Current.mods, Config.Current.key);
        screenLabel.Text = L.T("screen");
        screen.Text = Screens.Text();
        preview.Text = L.T("preview");
        autostartLabel.Text = L.T("autostart");
        autostart.Text = L.T(Setup.Autostart ? "on" : "off");
        autostart.AccessibleName = autostartLabel.Text + ": " + autostart.Text; // "An" steht hier zweimal
        cloudLabel.Text = L.T("cloud");
        cloudButton.Text = L.T(Config.Current.cloudOn ? "on" : "off");
        linkLabel.Text = L.T("link");
        saveLink.Text = L.T("save");
        hint.Text = problem != "" ? problem : recording ? L.T("keyRule")
            : Config.Current.cloudOn ? cloud.Info : "";
    }

    void Check()
    {
        checking = true;
        status = "";
        Fill();
        var w = new BackgroundWorker();
        w.DoWork += delegate(object s, DoWorkEventArgs e) { e.Result = Updater.Find(); };
        w.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs e)
        {
            checking = false;
            if (e.Error == null && e.Result != null)
            {
                if (!IsDisposed) Close();
                found((Updater.Release)e.Result);
                return;
            }
            if (IsDisposed) return;
            status = e.Error == null ? L.T("upToDate") : L.T("checkFailed") + " " + e.Error.GetBaseException().Message;
            Fill();
        };
        w.RunWorkerAsync();
    }

    void OpenGitHub()
    {
        try { Process.Start("https://github.com/" + Updater.Repo); }
        catch (Exception x) { status = problem = x.GetBaseException().Message; Fill(); }
    }

    void ChooseLanguage()
    {
        if (recording) StopRecording();
        var menu = new ContextMenuStrip { ShowImageMargin = false, Font = Font, Renderer = new MenuRenderer() };
        AddLanguage(menu, "auto", L.T("auto"));
        for (int i = 0; i < L.Codes.Length; i++) AddLanguage(menu, L.Codes[i], L.Names[i]);
        menu.Closed += delegate { BeginInvoke(new Action(menu.Dispose)); };
        menu.Show(language, 0, language.Height);
    }

    void AddLanguage(ContextMenuStrip menu, string code, string name)
    {
        ToolStripMenuItem item = AddItem(menu, name, delegate
        {
            Config.Current.language = code;
            status = "";
            Save();
        });
        if (code == Config.Current.language) item.Font = new Font(Font, FontStyle.Bold);
    }

    /// Liste mit Haken. Sie bleibt beim Anklicken offen, damit man mehrere waehlen kann
    void ChooseScreen()
    {
        if (recording) StopRecording();
        var menu = new ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true, Font = Font, Renderer = new MenuRenderer() };
        List<Screen> all = Screens.All();
        AddScreen(menu, "", L.T("allScreens"));
        for (int i = 0; i < all.Count; i++)
            AddScreen(menu, all[i].DeviceName, L.T("screenNo", (i + 1).ToString())
                + " (" + all[i].Bounds.Width + " × " + all[i].Bounds.Height + ")");
        MarkScreens(menu);
        menu.Closing += delegate(object s, ToolStripDropDownClosingEventArgs e)
        {
            if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) e.Cancel = true;
        };
        menu.Closed += delegate { BeginInvoke(new Action(menu.Dispose)); };
        menu.Show(screen, 0, screen.Height);
    }

    void AddScreen(ContextMenuStrip menu, string device, string name)
    {
        ToolStripMenuItem item = AddItem(menu, name, delegate
        {
            Screens.Toggle(device);
            Save();
            MarkScreens(menu);
        });
        item.Tag = device;
        item.Width = Box(0, 0, 270, 0).Width; // Platz fuer Haken und Aufloesung
    }

    static void MarkScreens(ContextMenuStrip menu)
    {
        List<string> on = Screens.Active().ConvertAll(s => s.DeviceName);
        bool all = on.Count == Screens.All().Count;
        foreach (ToolStripMenuItem item in menu.Items)
            item.Checked = (string)item.Tag == "" ? all : on.Contains((string)item.Tag);
    }

    void ToggleAutostart()
    {
        if (recording) StopRecording();
        problem = "";
        try { Setup.Autostart = !Setup.Autostart; }
        catch (Exception x) { problem = L.T("saveFailed") + " " + x.GetBaseException().Message; }
        Fill();
    }

    void ChooseCloud()
    {
        if (recording) StopRecording();
        var menu = new ContextMenuStrip { ShowImageMargin = false, Font = Font, Renderer = new MenuRenderer() };
        if (Config.Current.cloudOn)
        {
            AddItem(menu, L.T("copySetup"), CopySetup);
            AddItem(menu, L.T("copyLink"), CopyLink);
            AddItem(menu, L.T("turnOff"), delegate { SetCloud(false); });
        }
        else AddItem(menu, L.T("turnOn"), delegate { SetCloud(true); if (problem == "") CopySetup(); });
        menu.Closed += delegate { BeginInvoke(new Action(menu.Dispose)); };
        menu.Show(cloudButton, 0, cloudButton.Height);
    }

    void SetCloud(bool on)
    {
        if (on)
        {
            if (!SaveLink()) return; // vielleicht eingetippt, aber noch nicht gespeichert
            if (Config.Current.cloudHost == "") { problem = L.T("needDatabase"); Fill(); return; }
            if (Config.Current.cloud == "") Config.Current.cloud = Cloud.NewChannel();
        }
        Config.Current.cloudOn = on;
        Save();
        cloud.Start(Config.Current);
    }

    /// Speichert den Link lokal in settings.json. Ein leeres Feld entfernt ihn und schaltet die Cloud aus
    bool SaveLink()
    {
        if (recording) StopRecording();
        string channel = "", host = link.Text.Trim() == "" ? "" : Cloud.HostOf(link.Text, out channel);
        if (host == null) { problem = L.T("linkBad"); Fill(); return false; }
        bool fromPc = channel != ""; // Link von einem anderen PC: Kanal uebernehmen und gleich einschalten
        bool changed = host != Config.Current.cloudHost
            || (fromPc && (channel != Config.Current.cloud || !Config.Current.cloudOn));
        Config.Current.cloudHost = host;
        if (fromPc)
        {
            Config.Current.cloud = channel;
            Config.Current.cloudOn = true;
        }
        if (host == "") Config.Current.cloudOn = false;
        else link.Text = "https://" + host;
        Save();
        if (changed) cloud.Start(Config.Current);
        if (problem != "") return false;
        problem = L.T(fromPc ? "pcLinked" : changed && Config.Current.cloudOn ? "linkChanged" : "saved");
        Fill();
        return true;
    }

    protected override void ApplyTheme()
    {
        base.ApplyTheme();
        link.BackColor = Theme.Back;
        link.ForeColor = Theme.Ink;
    }

    void CopyLink() { Copy(Cloud.PcLink(Config.Current.cloudHost, Config.Current.cloud), L.T("linkCopied")); }

    void CopySetup()
    {
        Copy(Cloud.SetupScript(Config.Current.cloudHost, Config.Current.cloud), L.T("setupCopied", Config.Current.cloudHost));
    }

    void Copy(string text, string message)
    {
        try { Clipboard.SetText(text); problem = message; }
        catch (Exception x) { problem = L.T("copyFailed") + " " + x.GetBaseException().Message; }
        Fill();
    }

    ToolStripMenuItem AddItem(ContextMenuStrip menu, string name, Action click)
    {
        var item = new ToolStripMenuItem(name) { AutoSize = false, Size = new Size(language.Width - 4, language.Height) };
        item.Click += delegate { click(); };
        menu.Items.Add(item);
        return item;
    }

    void Save()
    {
        problem = "";
        try { Config.Current.Save(); }
        catch (Exception x) { problem = L.T("saveFailed") + " " + x.GetBaseException().Message; }
        Fill();
    }

    void Record()
    {
        hotkey.Clear(); // damit auch die jetzige Kombination hier ankommt
        recording = true;
        problem = "";
        Fill();
    }

    void StopRecording()
    {
        recording = false;
        hotkey.Set(Config.Current.mods, Config.Current.key);
        Fill();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys data)
    {
        Keys k = data & Keys.KeyCode;
        if (!recording)
        {
            if (data == Keys.Enter && link.Focused) { SaveLink(); return true; }
            if (data != Keys.Escape) return base.ProcessCmdKey(ref msg, data);
            if (inSettings) Switch(false); else Close();
            return true;
        }
        if (k == Keys.Menu || k == Keys.ControlKey || k == Keys.ShiftKey || k == Keys.LWin || k == Keys.RWin) return true;
        if (data == Keys.Escape) { problem = ""; StopRecording(); return true; }
        int mods = ((data & Keys.Alt) != 0 ? Hotkey.Alt : 0) | ((data & Keys.Control) != 0 ? Hotkey.Ctrl : 0)
            | ((data & Keys.Shift) != 0 ? Hotkey.Shift : 0);
        if (!Hotkey.Valid(mods, k)) return true; // die Regel steht schon da
        if (!hotkey.Set(mods, (int)k))
        {
            problem = L.T("keyTaken", Hotkey.Name(mods, (int)k));
            StopRecording();
            return true;
        }
        recording = false;
        Config.Current.mods = mods;
        Config.Current.key = (int)k;
        Save();
        return true;
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!closing) Close(); // wie jedes Menue: Klick daneben schliesst
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        closing = true;
        refresh.Stop();
        if (recording) StopRecording();
        base.OnFormClosing(e);
    }
}

/// Auswahlliste in den Claude-Farben
class MenuRenderer : ToolStripProfessionalRenderer
{
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) { e.Graphics.Clear(Theme.Back); }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using (var pen = new Pen(Theme.Line)) e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        using (var brush = new SolidBrush(e.Item.Selected ? Theme.Clay : Theme.Back))
            e.Graphics.FillRectangle(brush, new Rectangle(1, 0, e.Item.Width - 2, e.Item.Height));
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { } // kein grauer Streifen hinter den Haken

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        float u = e.Item.Height / 32f, x = e.ImageRectangle.X + e.ImageRectangle.Width / 2f, y = e.Item.Height / 2f;
        SmoothingMode old = e.Graphics.SmoothingMode;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var pen = new Pen(e.Item.Selected ? Color.White : Theme.Clay, 2 * u))
            e.Graphics.DrawLines(pen, new[] { new PointF(x - 5 * u, y), new PointF(x - 1.5f * u, y + 4 * u), new PointF(x + 5.5f * u, y - 4 * u) });
        e.Graphics.SmoothingMode = old;
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Selected ? Color.White : Theme.Ink;
        base.OnRenderItemText(e);
    }
}

/// Kleines Fenster unten rechts: neue Version installieren oder jetzt nicht
class UpdatePopup : ClaudeForm
{
    readonly Updater.Release release;
    readonly ClaudeButton install = new ClaudeButton(true), later = new ClaudeButton(false);

    public UpdatePopup(Updater.Release r) : base(370, 158)
    {
        release = r;
        title.Text = L.T("updateTitle");
        info.Text = L.T("newVersion", Updater.Pretty(r.Version)) + "\n" + L.T("installed", Updater.Pretty(Updater.Current));
        install.Text = L.T("install");
        install.Bounds = Box(118, 112, 114, 32);
        later.Text = L.T("later");
        later.Bounds = Box(240, 112, 114, 32);
        install.Click += delegate { Start(); };
        later.Click += delegate { Close(); };
        CancelButton = later;
        Controls.AddRange(new Control[] { install, later });
        PlaceAbove(null);
    }

    // Beim Tippen nicht den Fokus wegnehmen
    protected override bool ShowWithoutActivation { get { return true; } }

    void Start()
    {
        install.Enabled = later.Enabled = false;
        info.Text = L.T("loading", Updater.Pretty(release.Version));
        var w = new BackgroundWorker();
        w.DoWork += delegate(object s, DoWorkEventArgs e) { Updater.Download(release); };
        w.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs e)
        {
            if (IsDisposed) return; // Fenster inzwischen geschlossen
            try
            {
                if (e.Error != null) throw e.Error;
                Application.Exit(); // weiter in Updater.Finish
            }
            catch (Exception x)
            {
                info.Text = L.T("updateFailed") + "\n" + x.GetBaseException().Message;
                install.Text = L.T("retry");
                install.Enabled = later.Enabled = true;
            }
        };
        w.RunWorkerAsync();
    }
}

/// Installiert, aktualisiert und entfernt das Programm fuer den angemeldeten Nutzer.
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

    static bool quiet, test, updated;
    static int keep; // alte Version, die beim Update noch aufpasst
    static string dir, exe, legacy, settings, shortcut; // legacy: Datei bis 1.2.2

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
            else if (a == "/updated") // vom Update gestartet
            {
                mode = "/install";
                updated = true;
                if (i + 1 < args.Length) int.TryParse(args[++i], out keep);
            }
            else if (a == "/uninstall" || a == "uninstall") mode = "/uninstall";
            else if (a == "/test" && i + 1 < args.Length)
            {
                test = true;
                home = startup = Path.GetFullPath(args[++i]);
            }
            else { Say("Unbekannte Option: " + args[i], MessageBoxIcon.Error); return 2; }
        }
        dir = Path.Combine(home, ".claude-rand");
        exe = Path.Combine(dir, Updater.Asset);
        legacy = Path.Combine(dir, Updater.LegacyAsset);
        settings = Path.Combine(home, ".claude", "settings.json");
        shortcut = Path.Combine(startup, "ClaudeRand.lnk");

        try
        {
            if (mode == "" && quiet) mode = "/install";
            if (mode == "") mode = Ask();
            if (mode == "/install")
            {
                Install();
                if (updated && Same(Application.ExecutablePath, legacy)) WaitForOld();
            }
            else if (mode == "/uninstall") Uninstall();
            return 0;
        }
        catch (Exception e)
        {
            Say("Das hat nicht geklappt:\n\n" + e.GetBaseException().Message, MessageBoxIcon.Error);
            return 1;
        }
    }

    /// Update von 1.2.2 oder aelter: Die alte Version prueft 30 Sekunden lang, ob ClaudeRand.exe laeuft,
    /// sonst macht sie das Update rueckgaengig. So lange offen bleiben, auch wenn die Meldung schon zu ist
    static void WaitForOld()
    {
        try { using (Process p = Process.GetProcessById(keep)) p.WaitForExit(60000); }
        catch (Exception) { } // schon beendet
    }

    static string Ask()
    {
        if (File.Exists(exe) || File.Exists(legacy))
        {
            DialogResult r = MessageBox.Show(
                "Claude Border Info ist schon installiert.\n\nJa = aktualisieren\nNein = entfernen",
                Program.Name, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            return r == DialogResult.Yes ? "/install" : r == DialogResult.No ? "/uninstall" : "";
        }
        return MessageBox.Show(
            "Claude Border Info zeigt am Bildschirmrand, was Claude Code gerade macht.\n\n" +
            "Das Setup\n" +
            "  - installiert das Programm nach " + dir + "\n" +
            "  - startet es k\u00fcnftig mit Windows\n" +
            "  - tr\u00e4gt Status-Hooks in die Claude-Einstellungen ein\n\nJetzt installieren?",
            Program.Name, MessageBoxButtons.OKCancel, MessageBoxIcon.Information)
            == DialogResult.OK ? "/install" : "";
    }

    static void Install()
    {
        // Zuerst pruefen: ist settings.json unlesbar, wird gar nichts veraendert
        Dictionary<string, object> json = ReadSettings();

        Directory.CreateDirectory(dir);
        Stop(exe, keep);
        Stop(legacy, keep);
        // Diese laufende Datei an ihren Platz kopieren (kein Auspacken, kein zweites Programm)
        string self = Application.ExecutablePath;
        if (!Same(self, exe))
        {
            byte[] bytes = File.ReadAllBytes(self);
            Retry(delegate { File.WriteAllBytes(exe, bytes); });
        }

        // Ab jetzt laeuft die Frist zum Aufraeumen, siehe Updater.Clean
        if (File.Exists(legacy) && !Same(self, legacy))
            try { Retry(delegate { File.SetLastWriteTimeUtc(legacy, DateTime.UtcNow); }); } catch (Exception) { }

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
            k.SetValue("DisplayName", Program.Name);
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
            Say("Claude Border Info ist installiert und l\u00e4uft, startet aber nicht automatisch mit Windows.\n\n" +
                "Der Autostart-Eintrag konnte nicht angelegt werden:\n" + autostartError +
                "\n\nH\u00e4ufige Ursache ist ein Virenscanner. Wenn du Claude Border Info vertraust, lass es dort zu " +
                "und starte das Setup erneut.", MessageBoxIcon.Warning);
            return;
        }
        if (updated) { Say(L.T("updated", Updater.Pretty(Updater.Current)), MessageBoxIcon.Information); return; }
        Say("Claude Border Info ist installiert und l\u00e4uft.\n\nDas Men\u00fc \u00f6ffnest du mit Alt+C (in den Einstellungen \u00e4nderbar).\n\nEntfernen kannst du es in den Windows-Einstellungen unter Apps.",
            MessageBoxIcon.Information);
    }

    static void Uninstall()
    {
        string self = Application.ExecutablePath;
        if (!test && Same(Path.GetDirectoryName(self), dir))
        {
            // Eine laufende Datei kann sich nicht selbst loeschen: aus Temp weitermachen
            string copy = Path.Combine(Path.GetTempPath(), "BorderInfo-Uninstall.exe");
            File.Copy(self, copy, true);
            Process.Start(copy, "/uninstall" + (quiet ? " /quiet" : ""));
            return;
        }
        if (!quiet && MessageBox.Show("Claude Border Info entfernen?", Program.Name,
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

        // Hooks zuerst, damit Claude keine geloeschte Datei mehr aufruft
        Dictionary<string, object> json = ReadSettings();
        if (RemoveHooks(json, false)) WriteSettings(json);
        Stop(exe, 0);
        Stop(legacy, 0);
        RemoveAutostart();
        if (Directory.Exists(dir)) Retry(delegate { Directory.Delete(dir, true); });
        if (test) return;
        Registry.CurrentUser.DeleteSubKeyTree(RegKey, false);
        Say("Claude Border Info ist entfernt.", MessageBoxIcon.Information);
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

    /// Entfernt nur Hooks, die BorderInfo.exe aufrufen.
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
        return h != null && h.TryGetValue("command", out c) && c is string && (Same((string)c, exe) || Same((string)c, legacy));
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
    // Hier merkt sich der Task-Manager, was dort unter Autostart deaktiviert ist
    const string ApprovedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    const string RunName = "ClaudeRand";

    /// Schalter in den Einstellungen. Aus heisst dasselbe wie "Deaktiviert" im Task-Manager:
    /// Der Eintrag selbst bleibt, deshalb schaltet ein Update den Autostart nicht wieder ein
    public static bool Autostart
    {
        get
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKeyPath))
            {
                string run = k == null ? null : k.GetValue(RunName) as string;
                if (run == null || !Same(run.Trim('"'), Application.ExecutablePath)) return false;
            }
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(ApprovedKeyPath))
            {
                byte[] b = k == null ? null : k.GetValue(RunName) as byte[];
                return b == null || b.Length == 0 || (b[0] & 1) == 0; // ungerade: deaktiviert
            }
        }
        set
        {
            if (value)
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                    k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
                ForgetDisabled();
                return;
            }
            var b = new byte[12]; // 3 und der Zeitpunkt, so wie es der Task-Manager schreibt
            b[0] = 3;
            BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(b, 4);
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(ApprovedKeyPath))
                k.SetValue(RunName, b, RegistryValueKind.Binary);
        }
    }

    static void ForgetDisabled()
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(ApprovedKeyPath, true))
            if (k != null) k.DeleteValue(RunName, false);
    }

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
        ForgetDisabled();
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

    /// Beendet das Programm an diesem Platz, aber nie sich selbst und nicht den Prozess keepId
    public static void Stop(string path, int keepId)
    {
        foreach (Process p in At(path))
            using (p)
            {
                if (p.Id == keepId) continue;
                try { p.Kill(); p.WaitForExit(5000); } catch (Exception) { } // gerade beendet
            }
    }

    public static bool Running(string path)
    {
        List<Process> found = At(path);
        foreach (Process p in found) p.Dispose();
        return found.Count > 0;
    }

    /// Andere Prozesse mit genau dieser Datei, nicht fremde Kopien
    static List<Process> At(string path)
    {
        var found = new List<Process>();
        int me = Process.GetCurrentProcess().Id;
        foreach (Process p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            bool hit = false;
            try { hit = p.Id != me && Same(p.MainModule.FileName, path); }
            catch (Exception) { } // gerade beendet oder fremder Nutzer
            if (hit) found.Add(p); else p.Dispose();
        }
        return found;
    }

    /// Ein gerade laufender Hook kann Dateien kurz sperren
    public static void Retry(Action a)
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
        else MessageBox.Show(text, Program.Name, MessageBoxButtons.OK, icon);
    }
}
