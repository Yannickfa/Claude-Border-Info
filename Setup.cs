// ClaudeRand-Setup: installiert, aktualisiert und entfernt ClaudeRand fuer den angemeldeten Nutzer.
//   (ohne Angabe)   fragt nach
//   /install        installieren oder aktualisieren
//   /uninstall      entfernen
//   /quiet          ohne Meldungen (mit /install oder /uninstall; allein = /install)
//   /test <Ordner>  nur fuer Tests: arbeitet in <Ordner> statt im Nutzerprofil
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("ClaudeRand Setup")]
[assembly: AssemblyVersion("1.0.0.0")]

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
    static string dir, exe, uninstaller, settings, shortcut;

    [STAThread]
    static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        string mode = "", home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].ToLowerInvariant();
            if (a == "/quiet") quiet = true;
            else if (a == "/install" || a == "/uninstall") mode = a;
            else if (a == "/test" && i + 1 < args.Length)
            {
                test = true;
                home = startup = Path.GetFullPath(args[++i]);
            }
            else { Say("Unbekannte Option: " + args[i], MessageBoxIcon.Error); return 2; }
        }
        dir = Path.Combine(home, ".claude-rand");
        exe = Path.Combine(dir, "ClaudeRand.exe");
        uninstaller = Path.Combine(dir, "Uninstall.exe");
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
                "ClaudeRand Setup", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            return r == DialogResult.Yes ? "/install" : r == DialogResult.No ? "/uninstall" : "";
        }
        return MessageBox.Show(
            "ClaudeRand zeigt am Bildschirmrand, was Claude Code gerade macht.\n\n" +
            "Das Setup\n" +
            "  - installiert das Programm nach " + dir + "\n" +
            "  - startet es künftig mit Windows\n" +
            "  - trägt Status-Hooks in die Claude-Einstellungen ein\n\nJetzt installieren?",
            "ClaudeRand Setup", MessageBoxButtons.OKCancel, MessageBoxIcon.Information)
            == DialogResult.OK ? "/install" : "";
    }

    static void Install()
    {
        // Zuerst pruefen: ist settings.json unlesbar, wird gar nichts veraendert
        Dictionary<string, object> json = ReadSettings();

        Directory.CreateDirectory(dir);
        StopWatcher();
        using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("ClaudeRand.exe"))
        using (var m = new MemoryStream())
        {
            s.CopyTo(m);
            Retry(delegate { File.WriteAllBytes(exe, m.ToArray()); });
        }
        string self = Application.ExecutablePath;
        if (!Same(self, uninstaller)) Retry(delegate { File.Copy(self, uninstaller, true); });

        RemoveHooks(json, true);
        AddHooks(json);
        WriteSettings(json);

        // Ohne Autostart ist das Programm trotzdem nutzbar, deshalb hier nicht abbrechen
        string autostartError = null;
        try { CreateShortcut(); }
        catch (Exception e) { autostartError = e.GetBaseException().Message; }
        if (test) { if (autostartError != null) throw new Exception(autostartError); return; }
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RegKey))
        {
            k.SetValue("DisplayName", "ClaudeRand");
            k.SetValue("DisplayVersion", Assembly.GetExecutingAssembly().GetName().Version.ToString(3));
            k.SetValue("DisplayIcon", exe);
            k.SetValue("InstallLocation", dir);
            k.SetValue("UninstallString", "\"" + uninstaller + "\" /uninstall");
            k.SetValue("QuietUninstallString", "\"" + uninstaller + "\" /uninstall /quiet");
            k.SetValue("NoModify", 1);
            k.SetValue("NoRepair", 1);
        }
        // Ueber den Explorer, damit das Programm nicht an einem Terminal haengt
        Process.Start("explorer.exe", "\"" + exe + "\"");
        if (autostartError != null)
        {
            Say("ClaudeRand ist installiert und läuft, startet aber nicht automatisch mit Windows.\n\n" +
                "Die Verknüpfung im Autostart-Ordner konnte nicht angelegt werden:\n" + autostartError +
                "\n\nHäufige Ursache ist ein Virenscanner. Wenn du ClaudeRand vertraust, lass es dort zu " +
                "und starte das Setup erneut.", MessageBoxIcon.Warning);
            return;
        }
        Say("ClaudeRand ist installiert und läuft.\n\nEntfernen kannst du es in den Windows-Einstellungen unter Apps.",
            MessageBoxIcon.Information);
    }

    static void Uninstall()
    {
        string self = Application.ExecutablePath;
        if (!test && Same(self, uninstaller))
        {
            // Eine laufende Datei kann sich nicht selbst loeschen: aus Temp weitermachen
            string copy = Path.Combine(Path.GetTempPath(), "ClaudeRand-Uninstall.exe");
            File.Copy(self, copy, true);
            Process.Start(copy, "/uninstall" + (quiet ? " /quiet" : ""));
            return;
        }
        if (!quiet && MessageBox.Show("ClaudeRand entfernen?", "ClaudeRand Setup",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;

        // Hooks zuerst, damit Claude keine geloeschte Datei mehr aufruft
        Dictionary<string, object> json = ReadSettings();
        if (RemoveHooks(json, false)) WriteSettings(json);
        StopWatcher();
        if (File.Exists(shortcut)) File.Delete(shortcut);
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
            throw new Exception("Die Claude-Einstellungen sind kein gültiges JSON, es wurde nichts verändert:\n" + settings);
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
        foreach (Process p in Process.GetProcessesByName("ClaudeRand"))
            using (p)
            {
                // Auch aus anderen Ordnern gestartete Kopien: es kann nur ein Waechter laufen
                try { if (!test || Same(p.MainModule.FileName, exe)) { p.Kill(); p.WaitForExit(5000); } }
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
        else MessageBox.Show(text, "ClaudeRand Setup", MessageBoxButtons.OK, icon);
    }
}
