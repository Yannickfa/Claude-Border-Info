# Nur fuer GitHub Actions: installiert das gebaute Programm auf dem Wegwerf-Rechner, prueft Hook und Menue.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
$root = Split-Path $PSScriptRoot
$shots = New-Item -ItemType Directory -Force "$root\bilder"
$dir = "$env:USERPROFILE\.claude-rand"
$exe = "$dir\ClaudeRand.exe"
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
function Dump {
    foreach ($p in Get-Process ClaudeRand -ErrorAction SilentlyContinue) {
        $pc = New-Object System.Windows.Automation.PropertyCondition $auto::ProcessIdProperty, $p.Id
        foreach ($e in $auto::RootElement.FindAll($scope::Descendants, $pc)) {
            $c = $e.Current
            Write-Host ("  {0} '{1}' {2} sichtbar={3}" -f $c.ControlType.ProgrammaticName, $c.Name, $c.BoundingRectangle, !$c.IsOffscreen)
        }
    }
}
function Click($name) {
    $c = New-Object System.Windows.Automation.PropertyCondition $auto::NameProperty, $name
    for ($n = 0; $n -lt 20; $n++) {
        foreach ($p in Get-Process ClaudeRand -ErrorAction SilentlyContinue) {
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
    foreach ($p in Get-Process ClaudeRand) {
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
    public static void Click(int x, int y) { SetCursorPos(x, y); mouse_event(2, 0, 0, 0, UIntPtr.Zero); mouse_event(4, 0, 0, 0, UIntPtr.Zero); }
}
'@

$p = Start-Process "$root\dist\ClaudeRand.exe" '/install', '/quiet' -Wait -PassThru
Check ($p.ExitCode -eq 0) 'Installation'
Check ((Get-FileHash $exe).Hash -eq (Get-FileHash "$root\dist\ClaudeRand.exe").Hash) 'Programm kopiert'
Check ((Get-Content "$env:USERPROFILE\.claude\settings.json" -Raw) -match 'ClaudeRand') 'Hooks eingetragen'

$in = "$env:TEMP\ereignis.json"
[IO.File]::WriteAllText($in, '{"session_id":"test-1","hook_event_name":"UserPromptSubmit"}')
Get-Process ClaudeRand -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Process $exe 'hook' -RedirectStandardInput $in -Wait
Check ((Get-Content "$dir\state\test-1.json" -Raw) -match '"status":"work"') 'Hook schreibt den Status'

[IO.File]::WriteAllText("$dir\settings.json", '{"language":"de","mods":1,"key":67}')
Start-Process $exe; Start-Sleep 3
Check (@(Get-Process ClaudeRand).Count -eq 1) 'Programm laeuft'
Start-Process $exe; Start-Sleep 2   # zweiter Start oeffnet das Menue
Shot '1-menue'
Click 'Einstellungen'; Shot '2-einstellungen'

function Settings { Get-Content "$dir\settings.json" -Raw }
# Tippt in das Feld links neben "Speichern"; alles markieren ersetzt den alten Inhalt
function EnterLink($text) {
    Click 'Speichern'   # nur um die Lage zu kennen
    [Mouse]::Click([int]($script:last.X - 60), [int]($script:last.Y + 16)); Start-Sleep -Milliseconds 300
    [System.Windows.Forms.SendKeys]::SendWait('{HOME}+{END}{DEL}' + $text); Start-Sleep -Milliseconds 300
}
$link = 'beispiel-default-rtdb.europe-west1.firebasedatabase.app'

[System.Windows.Forms.Clipboard]::SetText("https://$link/")
Click 'Aus'; Shot '3-auswahl'; ClickItem 0; Shot '4-ohne-datenbank'
Check (!((Settings) -match '"cloudOn":true')) 'Ohne Link bleibt die Cloud aus, auch mit Link in der Zwischenablage'

EnterLink 'https://example.com'; Click 'Speichern'; Shot '5-falscher-link'
Check (!((Settings) -match 'example')) 'Falscher Link wird nicht gespeichert'
EnterLink "https://$link/"; Start-Sleep 2; Click 'Speichern'; Shot '6-gespeichert'; Dump
Check ((Settings) -match [regex]::Escape("`"cloudHost`":`"$link`"")) 'Link lokal gespeichert, Getipptes bleibt stehen'

Get-Process ClaudeRand | Stop-Process -Force
Start-Process $exe; Start-Sleep 3; Start-Process $exe; Start-Sleep 2
Click 'Einstellungen'; Shot '7-nach-neustart'
Click 'Aus'; ClickItem 0; Shot '8-eingeschaltet'
Check ((Settings) -match '"cloudOn":true') 'Nach Neustart mit gespeichertem Link eingeschaltet'
Check ([System.Windows.Forms.Clipboard]::GetText() -match ('^curl .*/v[0-9.]+/cloud/border-info\.py .* install ' + [regex]::Escape($link) + ' border-info-[0-9a-f]{32} \|\| true')) 'Setup-Skript kopiert'

EnterLink 'neu.firebaseio.com{ENTER}'; Shot '9-geaendert'
Check ((Settings) -match '"cloudHost":"neu.firebaseio.com"') 'Enter speichert, auch ohne https'
Click 'An'; ClickItem 1
Check ((Settings) -match '"cloudOn":false') 'Cloud ausgeschaltet'
Click 'Aus'; ClickItem 0
Check ((Settings) -match '"cloudOn":true') 'Cloud wieder eingeschaltet'
EnterLink '{ENTER}'
Check ((Settings) -match '"cloudHost":""' -and (Settings) -match '"cloudOn":false') 'Leeres Feld entfernt den Link'
Click ('Zur' + [char]0xFC + 'ck'); Shot '10-menue'; Dump

Get-Process ClaudeRand | Stop-Process -Force
$p = Start-Process "$root\dist\ClaudeRand.exe" '/uninstall', '/quiet' -Wait -PassThru
Check ($p.ExitCode -eq 0) 'Deinstallation'
