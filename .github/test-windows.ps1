# Nur fuer GitHub Actions: installiert das gebaute Programm auf dem Wegwerf-Rechner, prueft Hook und Menue.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
$root = Split-Path $PSScriptRoot
$shots = New-Item -ItemType Directory -Force "$root\bilder"
$dir = "$env:USERPROFILE\.claude-rand"
$exe = "$dir\BorderInfo.exe"
$auto = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]

function Check($ok, $what) { if (!$ok) { throw "Fehlgeschlagen: $what" }; Write-Host "OK  $what" }
function Shot($name) {
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $i = New-Object System.Drawing.Bitmap $b.Width, $b.Height
    $g = [System.Drawing.Graphics]::FromImage($i)
    $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
    $i.Save("$shots\$name.png"); $g.Dispose(); $i.Dispose()
}
# Zaehlt Punkte im Orange des Logos
function Orange($x, $y, $w, $h) {
    $i = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($i)
    $g.CopyFromScreen($x, $y, 0, 0, $i.Size)
    $n = 0
    for ($a = 0; $a -lt $w; $a++) { for ($b = 0; $b -lt $h; $b++) {
        $c = $i.GetPixel($a, $b); if ($c.R -gt 225 -and $c.G -gt 70 -and $c.G -lt 140 -and $c.B -lt 50) { $n++ }
    } }
    $g.Dispose(); $i.Dispose(); return $n
}
function TaskbarOrange {
    $b = [System.Windows.Forms.Screen]::PrimaryScreen; $h = $b.Bounds.Bottom - $b.WorkingArea.Bottom
    return Orange 0 $b.WorkingArea.Bottom $b.Bounds.Width $h
}
function Dump {
    foreach ($p in Get-Process BorderInfo -ErrorAction SilentlyContinue) {
        $pc = New-Object System.Windows.Automation.PropertyCondition $auto::ProcessIdProperty, $p.Id
        foreach ($e in $auto::RootElement.FindAll($scope::Descendants, $pc)) {
            $c = $e.Current
            Write-Host ("  {0} '{1}' {2} sichtbar={3}" -f $c.ControlType.ProgrammaticName, $c.Name, $c.BoundingRectangle, !$c.IsOffscreen)
        }
    }
}
function HasWindow {
    foreach ($p in Get-Process BorderInfo -ErrorAction SilentlyContinue) {
        $pc = New-Object System.Windows.Automation.PropertyCondition $auto::ProcessIdProperty, $p.Id
        foreach ($w in $auto::RootElement.FindAll($scope::Children, $pc)) { if ($w.Current.Name -eq 'Border Info') { return $true } }
    }
    return $false
}
# Mit Alt+C wie ein Nutzer: Nur dann gibt Windows dem Menue sicher den Fokus, ohne den es sich absichtlich schliesst
function Starts {
    Get-Event -SourceIdentifier start -ErrorAction SilentlyContinue | ForEach-Object {
        $e = $_.SourceEventArgs.NewEvent
        if ($e.ProcessName -match 'BorderInfo|ClaudeRand|explorer') { Write-Host ("INFO {0:HH:mm:ss.f} {1} {2}, gestartet von {3}" -f $_.TimeGenerated, $e.ProcessName, $e.ProcessID, $e.ParentProcessID) }
    }
}
function OpenMenu {
    # Ist es schon offen, wuerde Alt+C es schliessen
    if ([Mouse]::Vis()) { Write-Host 'INFO Menue war schon offen'; Starts; [Mouse]::AltC(); Start-Sleep 1 }
    [Mouse]::AltC(); Start-Sleep 2
    if (HasWindow) { return }
    $f = Get-Process -Id ([Mouse]::Foreground()) -ErrorAction SilentlyContinue
    Write-Host "INFO im Vordergrund: $($f.ProcessName) '$($f.MainWindowTitle)'"
    Shot 'fehler'
    throw 'Menue oeffnet sich nicht'
}
function Click($name) {
    $c = New-Object System.Windows.Automation.PropertyCondition $auto::NameProperty, $name
    for ($n = 0; $n -lt 20; $n++) {
        foreach ($p in Get-Process BorderInfo -ErrorAction SilentlyContinue) {
            $pc = New-Object System.Windows.Automation.PropertyCondition $auto::ProcessIdProperty, $p.Id
            foreach ($w in $auto::RootElement.FindAll($scope::Children, $pc)) {
                $e = $w.FindFirst($scope::Descendants, $c)
                if ($e) {
                    # Echter Mausklick: das Aufklappmenue wuerde InvokePattern blockieren
                    $r = $script:last = $e.Current.BoundingRectangle
                    [Mouse]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
                    Start-Sleep -Milliseconds 700
                    return
                }
            }
        }
        Start-Sleep -Milliseconds 250
    }
    Shot 'fehler'; Dump; throw "Nicht gefunden: $name"
}
# Eintraege eines Aufklappmenues haben fuer die Automatisierung keinen Namen: nach Position (32 Pixel hoch)
function ClickItem($index) {
    $c = New-Object System.Windows.Automation.PropertyCondition $auto::NameProperty, ''
    foreach ($p in Get-Process BorderInfo) {
        $pc = New-Object System.Windows.Automation.PropertyCondition $auto::ProcessIdProperty, $p.Id
        $both = New-Object System.Windows.Automation.AndCondition $c, $pc
        foreach ($w in $auto::RootElement.FindAll($scope::Descendants, $both)) {
            $r = $w.Current.BoundingRectangle
            if ($r.X -eq $script:last.X -and $r.Y -ge $script:last.Bottom - 1) {
                [Mouse]::Click([int]($r.X + 30), [int]($r.Y + 18 + 32 * $index))
                Start-Sleep -Milliseconds 700
                return
            }
        }
    }
    Shot 'fehler'; Dump; throw "Kein Aufklappmenue fuer Eintrag $index"
}
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class Mouse {
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint f, uint x, uint y, uint d, UIntPtr e);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    public static int Foreground() { int pid; GetWindowThreadProcessId(GetForegroundWindow(), out pid); return pid; }
    [DllImport("user32.dll")] static extern void keybd_event(byte k, byte s, uint f, UIntPtr e);
    public static void AltC() { foreach (int k in new[] { 18, 67, -67, -18 }) keybd_event((byte)Math.Abs(k), 0, k < 0 ? 2u : 0u, UIntPtr.Zero); }
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern IntPtr FindWindow(string c, string n);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, [Out] int[] r);
    public static int[] Rect() { var r = new int[4]; GetWindowRect(FindWindow(null, "Border Info"), r); return r; }
    // Meldungsfenster des Setups
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    public static bool Dialog() { return FindWindow("#32770", "Claude Border Info") != IntPtr.Zero; }
    public static void CloseDialog() { PostMessage(FindWindow("#32770", "Claude Border Info"), 0x10, IntPtr.Zero, IntPtr.Zero); }
    public static bool Vis() { IntPtr h = FindWindow(null, "Border Info"); return h != IntPtr.Zero && IsWindowVisible(h); }
    public static bool Border() { IntPtr h = FindWindow(null, "ClaudeRand"); return h != IntPtr.Zero && IsWindowVisible(h); }
    public static void Click(int x, int y) { SetCursorPos(x, y); mouse_event(2, 0, 0, 0, UIntPtr.Zero); mouse_event(4, 0, 0, 0, UIntPtr.Zero); }
}
'@

Register-CimIndicationEvent -ClassName Win32_ProcessStartTrace -SourceIdentifier start
Write-Host "INFO dieses Skript: $PID"
$p = Start-Process "$root\dist\BorderInfo.exe" '/install', '/quiet' -Wait -PassThru
Check ($p.ExitCode -eq 0) 'Installation'
Check ((Get-FileHash $exe).Hash -eq (Get-FileHash "$root\dist\BorderInfo.exe").Hash) 'Programm kopiert'
Check ((Get-Content "$env:USERPROFILE\.claude\settings.json" -Raw) -match 'BorderInfo.exe') 'Hooks eingetragen'

# Der Rechner ist gerade erst hochgefahren: Sein Autostart startet auch die neue Verknuepfung (wirkt wie
# ein zweiter Doppelklick), und andere Fenster draengen sich nach vorn. Abwarten, bis das vorbei ist
Start-Sleep 20

$in = "$env:TEMP\ereignis.json"
[IO.File]::WriteAllText($in, '{"session_id":"test-1","hook_event_name":"UserPromptSubmit"}')
Get-Process BorderInfo -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Process $exe 'hook' -RedirectStandardInput $in -Wait
Check ((Get-Content "$dir\state\test-1.json" -Raw) -match '"status":"work"') 'Hook schreibt den Status'

[IO.File]::WriteAllText("$dir\settings.json", '{"language":"de","mods":1,"key":67}')
Start-Process $exe; Start-Sleep 3
Check (@(Get-Process BorderInfo).Count -eq 1) 'Programm laeuft'
$before = TaskbarOrange
OpenMenu
Shot '1-menue'
$r = [Mouse]::Rect()
$n = Orange $r[0] $r[1] 40 34
Check ($n -ge 20) "Logo in der Titelleiste ($n Punkte)"
$n = (TaskbarOrange) - $before
Check ($n -ge 20) "Logo in der Taskleiste ($n Punkte mehr als vorher)"
Click 'Einstellungen'; Shot '2-einstellungen'

function Settings { Get-Content "$dir\settings.json" -Raw }
# Tippt in das Feld links neben "Speichern"; alles markieren ersetzt den alten Inhalt
function EnterLink($text) {
    Click 'Speichern'   # nur um die Lage zu kennen
    [Mouse]::Click([int]($script:last.X - 60), [int]($script:last.Y + 16)); Start-Sleep -Milliseconds 300
    [System.Windows.Forms.SendKeys]::SendWait('{HOME}+{END}{DEL}' + $text); Start-Sleep -Milliseconds 300
}

# Aus schreibt dasselbe wie der Task-Manager: Eintrag bleibt, erstes Byte ist 3
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$approvedKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
# "An" und "Aus" stehen auch bei der Cloud: den Knopf rechts neben der Beschriftung anklicken
function ClickAutostart {
    Click 'Autostart'
    [Mouse]::Click([int]($script:last.X + 246), [int]($script:last.Y + 16)); Start-Sleep -Milliseconds 700
}
function Approved { (Get-ItemProperty $approvedKey -ErrorAction SilentlyContinue).ClaudeRand }
ClickAutostart; Shot '2a-autostart-aus'
Check ((Approved)[0] -eq 3 -and (Approved).Length -eq 12) 'Autostart ausgeschaltet'
Check ((Get-ItemProperty $runKey).ClaudeRand -eq "`"$exe`"") 'Autostart-Eintrag bleibt dabei'
ClickAutostart
Check ($null -eq (Approved)) 'Autostart wieder eingeschaltet'
Remove-ItemProperty $runKey ClaudeRand
ClickAutostart
Check ((Get-ItemProperty $runKey).ClaudeRand -eq "`"$exe`"") 'Fehlender Autostart-Eintrag wird nachgetragen'
ClickAutostart   # bleibt aus bis zur Deinstallation

Check (![Mouse]::Border()) 'Ohne Claude kein Rand'
Click 'Vorschau'; Shot '2b-vorschau'
Check ([Mouse]::Border() -and [Mouse]::Vis()) 'Vorschau zeigt den Rand, das Menue bleibt offen'
Start-Sleep 4
Check (![Mouse]::Border() -and [Mouse]::Vis()) 'Vorschau verschwindet wieder'
Click 'Alle Bildschirme'; Shot '2c-bildschirme'; ClickItem 1; Shot '2d-letzter-haken'
Check ((Settings) -match '"screen":""') 'Der letzte Haken bleibt'
ClickItem 0   # bricht ab, wenn die Liste nach dem ersten Klick nicht mehr offen ist
Check ([Mouse]::Vis()) 'Die Liste bleibt beim Anklicken offen'
[System.Windows.Forms.SendKeys]::SendWait('{ESC}'); Start-Sleep 1
Check ([Mouse]::Vis()) 'Esc schliesst nur die Liste'
Click 'Vorschau'; Shot '2e-vorschau-nach-auswahl'
Check ([Mouse]::Border()) 'Vorschau nach der Auswahl'
# Der Testrechner hat nur einen Bildschirm: die Auswahl mit drei gedachten pruefen
$toggle = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exe)).GetType('Screens').GetMethod('Toggle', [Reflection.BindingFlags]'NonPublic,Static')
$three = [Collections.Generic.List[string]]@('D1', 'D2', 'D3')
foreach ($t in @(('', 'D2', 'D1,D3'), ('D1,D3', 'D1', 'D3'), ('D3', 'D3', 'D3'), ('D3', 'D1', 'D1,D3'), ('D1,D3', 'D2', ''), ('D3', '', ''), ('D9', 'D1', 'D9,D2,D3'), ('D2,D9', 'D1', 'D9,D1,D2'))) {
    $r = $toggle.Invoke($null, [object[]]@($t[0], $three, $t[1]))
    Check ($r -ceq $t[2]) "Auswahl '$($t[0])', Klick auf '$($t[1])': '$r'"
}
Start-Sleep 4

$link = 'beispiel-default-rtdb.europe-west1.firebasedatabase.app'

[System.Windows.Forms.Clipboard]::SetText("https://$link/")
Click 'Aus'; Shot '3-auswahl'; ClickItem 0; Shot '4-ohne-datenbank'
Check (!((Settings) -match '"cloudOn":true')) 'Ohne Link bleibt die Cloud aus, auch mit Link in der Zwischenablage'

EnterLink 'https://example.com'; Click 'Speichern'; Shot '5-falscher-link'
Check (!((Settings) -match 'example')) 'Falscher Link wird nicht gespeichert'
EnterLink "https://$link/"; Start-Sleep 2; Click 'Speichern'; Shot '6-gespeichert'; Dump
Check ((Settings) -match [regex]::Escape("`"cloudHost`":`"$link`"")) 'Link lokal gespeichert, Getipptes bleibt stehen'

Get-Process BorderInfo | Stop-Process -Force
Start-Process $exe; Start-Sleep 3; OpenMenu
Click 'Einstellungen'; Shot '7-nach-neustart'
Click 'Aus'; ClickItem 0; Shot '8-eingeschaltet'
Check ((Settings) -match '"cloudOn":true') 'Nach Neustart mit gespeichertem Link eingeschaltet'
Check ([System.Windows.Forms.Clipboard]::GetText() -match ('^curl .*/v[0-9.]+/cloud/border-info\.py .* install ' + [regex]::Escape($link) + ' border-info-[0-9a-f]{32} \|\| true')) 'Setup-Skript kopiert'

# Zweiter PC: leere Einstellungen, nur der kopierte Link
$channel = [regex]::Match((Settings), 'border-info-[0-9a-f]{32}').Value
Click 'An'; Shot '8b-auswahl'; ClickItem 1; Shot '8c-link-kopiert'
$pcLink = [System.Windows.Forms.Clipboard]::GetText()
Check ($pcLink -eq "https://$link/$channel") 'Link fuer anderen PC kopiert'
Get-Process BorderInfo | Stop-Process -Force
[IO.File]::WriteAllText("$dir\settings.json", '{"language":"de","mods":1,"key":67}')
Start-Process $exe; Start-Sleep 3; OpenMenu
Click 'Einstellungen'
EnterLink $pcLink.Substring(0, $pcLink.Length - 3); Click 'Speichern'
Check (!((Settings) -match 'cloudOn":true')) 'Unvollstaendiger Link wird abgelehnt'
EnterLink $pcLink; Click 'Speichern'; Shot '8d-zweiter-pc'; Dump
Check ((Settings) -match $channel -and (Settings) -match '"cloudOn":true' -and (Settings) -match [regex]::Escape($link)) 'Zweiter PC: nur Link einfuegen genuegt'

EnterLink 'neu.firebaseio.com{ENTER}'; Shot '9-geaendert'
Check ((Settings) -match '"cloudHost":"neu.firebaseio.com"') 'Enter speichert, auch ohne https'
Click 'An'; ClickItem 2
Check ((Settings) -match '"cloudOn":false') 'Cloud ausgeschaltet'
Click 'Aus'; ClickItem 0
Check ((Settings) -match '"cloudOn":true') 'Cloud wieder eingeschaltet'
EnterLink '{ENTER}'
Check ((Settings) -match '"cloudHost":""' -and (Settings) -match '"cloudOn":false') 'Leeres Feld entfernt den Link'
Click ('Zur' + [char]0xFC + 'ck'); Shot '10-menue'; Dump

Get-Process BorderInfo | Stop-Process -Force
$p = Start-Process "$root\dist\BorderInfo.exe" '/uninstall', '/quiet' -Wait -PassThru
Check ($p.ExitCode -eq 0) 'Deinstallation'
Check (!(Test-Path $dir)) 'Ordner entfernt'
Check ($null -eq (Approved) -and $null -eq (Get-ItemProperty $runKey).ClaudeRand) 'Autostart entfernt'

# ---- Umstieg von ClaudeRand.exe (bis 1.2.2) auf BorderInfo.exe ----
# Den Austausch macht der echte Update-Code der 1.2.2: Er wartet 30 Sekunden und nimmt sonst alles zurueck
$ProgressPreference = 'SilentlyContinue'
$legacy = "$dir\ClaudeRand.exe"
$new = "$root\dist\BorderInfo.exe"
$old = "$env:TEMP\alt\ClaudeRand.exe"
New-Item -ItemType Directory -Force "$env:TEMP\alt" | Out-Null
[Net.ServicePointManager]::SecurityProtocol = 'Tls12'
Invoke-WebRequest -UseBasicParsing 'https://github.com/Yannickfa/Claude-Border-Info/releases/download/v1.2.2/ClaudeRand.exe' -OutFile $old
Check ((Get-FileHash $old).Hash -eq '9ecd14070b121787fe4063d9a0e21817ce4538e5b7a94884afd81debb0373de0') 'Version 1.2.2 geladen'
$p = Start-Process $old '/install', '/quiet' -Wait -PassThru
Check ($p.ExitCode -eq 0 -and (Test-Path $legacy)) 'Version 1.2.2 installiert'
Start-Sleep 3
Get-Process ClaudeRand -ErrorAction SilentlyContinue | Stop-Process -Force
$mine = '{"language":"de","mods":1,"key":67}'
[IO.File]::WriteAllText("$dir\settings.json", $mine)

$script = "$env:TEMP\alt\update.ps1"
Set-Content $script @"
`$t = [Reflection.Assembly]::LoadFile('$old').GetType('Updater')
[byte[]]`$b = [IO.File]::ReadAllBytes('$new')
`$t.GetField('pending', [Reflection.BindingFlags]'NonPublic,Static').SetValue(`$null, `$b)
`$t.GetMethod('Finish').Invoke(`$null, `$null)
"@
$u = Start-Process powershell '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $script -PassThru
$null = $u.Handle   # sonst fehlt spaeter der ExitCode
for ($n = 0; $n -lt 40 -and ![Mouse]::Dialog(); $n++) { Start-Sleep -Milliseconds 500 }
Shot '11-umstieg'
Check ([Mouse]::Dialog()) 'Meldung nach dem Update'
[Mouse]::CloseDialog(); Start-Sleep 2
Check (![Mouse]::Dialog() -and !$u.HasExited) 'Meldung sofort geschlossen, die alte Version prueft noch'
Check (@(Get-Process ClaudeRand -ErrorAction SilentlyContinue).Count -eq 1) 'ClaudeRand.exe bleibt so lange offen'
if (!$u.WaitForExit(60000)) { Shot 'fehler'; throw 'Die alte Version meldet einen Fehler oder haengt' }
Check ($u.ExitCode -eq 0) 'Alte Version ist zufrieden'
Start-Sleep 3
Check (@(Get-Process ClaudeRand -ErrorAction SilentlyContinue).Count -eq 0) 'ClaudeRand.exe hat sich beendet'
Check (@(Get-Process BorderInfo).Count -eq 1) 'BorderInfo.exe laeuft'
$hash = (Get-FileHash $new).Hash
Check ((Get-FileHash $exe).Hash -eq $hash -and (Get-FileHash $legacy).Hash -eq $hash) 'Nichts rueckgaengig gemacht'
$hooks = Get-Content "$env:USERPROFILE\.claude\settings.json" -Raw
Check ($hooks -match 'BorderInfo\.exe' -and $hooks -notmatch 'ClaudeRand\.exe') 'Hooks zeigen nur auf BorderInfo.exe'
$run = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run').ClaudeRand
Check ($run -eq "`"$exe`"") 'Autostart zeigt auf BorderInfo.exe'
$apps = @(Get-ChildItem 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall' | Get-ItemProperty | Where-Object { $_.DisplayName -eq 'Claude Border Info' })
Check ($apps.Count -eq 1 -and $apps[0].UninstallString -match 'BorderInfo\.exe') 'Ein Eintrag in der App-Liste'
Check ((Get-Content "$dir\settings.json" -Raw) -eq $mine) 'Einstellungen erhalten'

# Aufgeraeumt wird bei der ersten Update-Suche, etwa eine Minute nach dem Start, aber erst nach einem Tag
Get-Process BorderInfo | Stop-Process -Force
(Get-Item $legacy).LastWriteTimeUtc = [DateTime]::UtcNow.AddDays(-2)
Start-Process $exe
for ($n = 0; $n -lt 100 -and (Test-Path $legacy); $n++) { Start-Sleep 1 }
Check (!(Test-Path $legacy) -and !(Test-Path "$dir\ClaudeRand.old.exe")) 'Alte Dateien nach einem Tag geloescht'
Check (@(Get-Process BorderInfo).Count -eq 1) 'BorderInfo.exe laeuft weiter'
$p = Start-Process $new '/uninstall', '/quiet' -Wait -PassThru
Check ($p.ExitCode -eq 0 -and !(Test-Path $dir)) 'Deinstallation nach dem Umstieg'
