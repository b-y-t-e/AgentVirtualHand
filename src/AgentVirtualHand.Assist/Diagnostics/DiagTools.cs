using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentVirtualHand.Assist.Diagnostics;

public enum DiagParamKind { String, Int, Bool, Choice }

public sealed record DiagParam(
    string Name,
    DiagParamKind Kind,
    string Help,
    bool Required = false,
    object? Default = null,
    int Min = int.MinValue,
    int Max = int.MaxValue,
    string[]? Choices = null,
    int MaxLength = 1024);

/// <summary>
/// Gotowe narzedzie diagnostyczne: staly skrypt Windows PowerShell 5.1, ktory tylko czyta.
/// Agent podaje wylacznie wartosci parametrow - trafiaja do skryptu jako base64 JSON-a, nigdy jako
/// tekst skryptu, wiec nie da sie nimi dopisac polecenia.
/// <see cref="BackgroundOnly"/>: trwa dluzej niz exec synchroniczny - wolno tylko przez /api/diag/start.
/// <see cref="AfterExit"/>: staly skrypt uruchamiany po zakonczeniu procesu z dowolnego powodu (takze zabicia),
/// sprzata to, czego cialo nie zdazylo posprzatac.
/// </summary>
public sealed record DiagTool(string Name, string Summary, DiagParam[] Params, string Body, bool Long = false,
    bool BackgroundOnly = false, string? AfterExit = null);

public static class DiagTools
{
    /// <summary>Wspolny poczatek: tryb bledow, kodowanie, argumenty i pomocnik do tabel.</summary>
    private const string Prelude = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $A = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{ARGS}}')) | ConvertFrom-Json
        function Show($rows) {
          $r = @($rows)
          if ($r.Count -eq 0) { 'No results.' } else { $r | Format-Table -AutoSize -Wrap | Out-String -Width 4096 }
        }
        function Mb($bytes) { if ($null -eq $bytes) { $null } else { [math]::Round([double]$bytes / 1MB, 1) } }

        """;

    /// <summary>
    /// Znacznik nagrywania cpu-profile z PID-em procesu, ktory je prowadzi: istnieje od startu wpr do jego
    /// zatrzymania. Zywy wlasciciel = nagrywanie trwa i nikt go nie rusza. Martwy wlasciciel (zabity) =
    /// nagrywanie zostalo po nas i trzeba je anulowac; cudzego nagrywania (bez znacznika) nie ruszamy.
    /// </summary>
    private const string CpuProfileMarker = """
        $marker = Join-Path (Join-Path $env:TEMP 'avh-diag') 'cpu-profile.recording'
        $markerOwner = Get-Content -LiteralPath $marker -TotalCount 1 -ErrorAction SilentlyContinue
        $markerOwnerAlive = $markerOwner -and (Get-Process -Id $markerOwner -ErrorAction SilentlyContinue)

        """;

    private const string CancelOrphanedCpuProfile = """
        if ($markerOwner -and -not $markerOwnerAlive) {
          wpr.exe -cancel 2>$null | Out-Null
          Remove-Item -LiteralPath $marker -Force -ErrorAction SilentlyContinue
        }

        """;

    private const string RefuseWhileCpuProfileRuns = """
        if ($markerOwnerAlive) { throw "Another cpu-profile run (process $markerOwner) is still recording - wait for it to finish." }

        """;

    public static IReadOnlyList<DiagTool> All { get; } =
    [
        new("system-load", "CPU and memory load, uptime, disks and the top processes by CPU over a 2 s sample.",
            [],
            """
            $os = Get-CimInstance Win32_OperatingSystem
            $cpu = (Get-CimInstance Win32_Processor | Measure-Object -Property LoadPercentage -Average).Average
            "Computer: $env:COMPUTERNAME   OS: $($os.Caption) $($os.Version)"
            "Uptime:   $([math]::Round(((Get-Date) - $os.LastBootUpTime).TotalHours, 1)) h (boot $($os.LastBootUpTime))"
            "CPU load: $cpu %   Cores: $([Environment]::ProcessorCount)"
            "Memory:   $([math]::Round($os.FreePhysicalMemory / 1MB, 1)) GB free of $([math]::Round($os.TotalVisibleMemorySize / 1MB, 1)) GB"
            ''
            Show (Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' | ForEach-Object {
              [pscustomobject]@{ Drive = $_.DeviceID; SizeGB = [math]::Round($_.Size / 1GB, 1); FreeGB = [math]::Round($_.FreeSpace / 1GB, 1) } })
            $first = @{}; Get-Process | ForEach-Object { $first[$_.Id] = $_.CPU }
            Start-Sleep -Seconds 2
            $cores = [Environment]::ProcessorCount
            'Top processes by CPU (2 s sample):'
            Show (Get-Process | ForEach-Object {
                $before = $first[$_.Id]
                if ($null -ne $before -and $null -ne $_.CPU) {
                  [pscustomobject]@{ Pid = $_.Id; Name = $_.ProcessName; CpuPct = [math]::Round(($_.CPU - $before) / 2 / $cores * 100, 1); WorkingSetMB = Mb $_.WorkingSet64 }
                } } | Sort-Object CpuPct -Descending | Select-Object -First 15)
            """),

        new("processes", "Running processes with memory, threads, handles, start time and command line.",
            [
                new("name", DiagParamKind.String, "Process name filter, wildcards allowed (e.g. 'Else*'). Empty = all."),
                new("sort", DiagParamKind.Choice, "Sort order.", Default: "memory", Choices: ["memory", "cpu", "name", "started"]),
                new("top", DiagParamKind.Int, "How many rows to show.", Default: 50, Min: 1, Max: 500),
            ],
            """
            $procs = Get-CimInstance Win32_Process
            if ($A.name) { $procs = $procs | Where-Object { $_.Name -like $A.name -or $_.Name -like ($A.name + '.exe') } }
            $live = @{}; Get-Process | ForEach-Object { $live[$_.Id] = $_ }
            $rows = foreach ($p in $procs) {
              $g = $live[[int]$p.ProcessId]
              [pscustomobject]@{
                Pid = $p.ProcessId; Name = $p.Name
                CpuSec = if ($g -and $null -ne $g.CPU) { [math]::Round($g.CPU, 1) } else { $null }
                WorkingSetMB = Mb $p.WorkingSetSize; PrivateMB = Mb $p.PrivatePageCount
                Threads = $p.ThreadCount; Handles = $p.HandleCount
                Started = if ($p.CreationDate) { $p.CreationDate.ToString('yyyy-MM-dd HH:mm:ss') } else { '' }
                CommandLine = $p.CommandLine
              }
            }
            $rows = switch ($A.sort) {
              'cpu' { $rows | Sort-Object CpuSec -Descending }
              'name' { $rows | Sort-Object Name }
              'started' { $rows | Sort-Object Started -Descending }
              default { $rows | Sort-Object WorkingSetMB -Descending }
            }
            Show ($rows | Select-Object -First $A.top)
            """),

        new("services", "Windows services: state, start mode, process id, account and executable path.",
            [
                new("name", DiagParamKind.String, "Filter on service name or display name, wildcards allowed (e.g. '*ELSE*'). Empty = all."),
                new("state", DiagParamKind.Choice, "Only services in this state.", Default: "any", Choices: ["any", "running", "stopped"]),
            ],
            """
            $s = Get-CimInstance Win32_Service
            if ($A.name) { $s = $s | Where-Object { $_.Name -like $A.name -or $_.DisplayName -like $A.name } }
            if ($A.state -eq 'running') { $s = $s | Where-Object State -eq 'Running' }
            if ($A.state -eq 'stopped') { $s = $s | Where-Object State -eq 'Stopped' }
            Show ($s | Sort-Object DisplayName | Select-Object Name, DisplayName, State, StartMode,
              @{ n = 'Pid'; e = { $_.ProcessId } }, @{ n = 'Account'; e = { $_.StartName } }, PathName)
            """),

        new("eventlog", "Windows event log entries (Application, System, ...) from the last hours.",
            [
                new("log", DiagParamKind.String, "Log name, e.g. Application, System.", Default: "Application", MaxLength: 200),
                new("hours", DiagParamKind.Int, "How far back.", Default: 24, Min: 1, Max: 24 * 90),
                new("level", DiagParamKind.Choice, "error = critical+error, warning = also warnings, all = everything.",
                    Default: "warning", Choices: ["error", "warning", "all"]),
                new("provider", DiagParamKind.String, "Source (provider) filter, wildcards allowed, e.g. '*ELSE*' or 'Application Error'."),
                new("contains", DiagParamKind.String, "Only entries whose message contains this text."),
                new("max", DiagParamKind.Int, "Maximum number of entries.", Default: 50, Min: 1, Max: 1000),
            ],
            """
            $filter = @{ LogName = $A.log; StartTime = (Get-Date).AddHours(-$A.hours) }
            if ($A.level -eq 'error') { $filter.Level = 1, 2 }
            if ($A.level -eq 'warning') { $filter.Level = 1, 2, 3 }
            try { $events = Get-WinEvent -FilterHashtable $filter -ErrorAction Stop }
            catch { if ($_.FullyQualifiedErrorId -like 'NoMatchingEventsFound*') { 'No results.'; return } else { throw } }
            if ($A.provider) { $events = $events | Where-Object ProviderName -like $A.provider }
            if ($A.contains) { $events = $events | Where-Object { $_.Message -and $_.Message.IndexOf($A.contains, [StringComparison]::OrdinalIgnoreCase) -ge 0 } }
            $n = 0
            foreach ($e in $events) {
              if ($n -ge $A.max) { "... more entries, raise 'max' or narrow the filter"; break }
              $msg = "$($e.Message)"; if ($msg.Length -gt 2000) { $msg = $msg.Substring(0, 2000) + ' ...' }
              "[$($e.TimeCreated.ToString('yyyy-MM-dd HH:mm:ss'))] $($e.LevelDisplayName) | $($e.ProviderName) | id $($e.Id)"
              $msg; ''
              $n++
            }
            if ($n -eq 0) { 'No results.' }
            """),

        new("tcp", "TCP connections and listening ports with the owning process.",
            [
                new("port", DiagParamKind.Int, "Local or remote port.", Min: 1, Max: 65535),
                new("pid", DiagParamKind.Int, "Owning process id.", Min: 0),
                new("state", DiagParamKind.Choice, "Connection state.", Default: "any", Choices: ["any", "listen", "established"]),
            ],
            """
            $c = Get-NetTCPConnection
            if ($A.port) { $c = $c | Where-Object { $_.LocalPort -eq $A.port -or $_.RemotePort -eq $A.port } }
            if ($null -ne $A.pid) { $c = $c | Where-Object OwningProcess -eq $A.pid }
            if ($A.state -eq 'listen') { $c = $c | Where-Object State -eq 'Listen' }
            if ($A.state -eq 'established') { $c = $c | Where-Object State -eq 'Established' }
            $names = @{}; Get-Process | ForEach-Object { $names[$_.Id] = $_.ProcessName }
            Show ($c | Sort-Object LocalPort | Select-Object -First 500 LocalAddress, LocalPort, RemoteAddress, RemotePort, State,
              @{ n = 'Pid'; e = { $_.OwningProcess } }, @{ n = 'Process'; e = { $names[[int]$_.OwningProcess] } })
            """),

        new("tcp-check", "Resolves a host name and tries a TCP connection to host:port (3 s timeout).",
            [
                new("host", DiagParamKind.String, "Host name or IP address.", Required: true, MaxLength: 255),
                new("port", DiagParamKind.Int, "TCP port.", Required: true, Min: 1, Max: 65535),
            ],
            """
            try { "Resolves to: " + (([Net.Dns]::GetHostAddresses($A.host) | ForEach-Object { $_.ToString() }) -join ', ') }
            catch { "DNS: $($_.Exception.GetBaseException().Message)" }
            $client = New-Object Net.Sockets.TcpClient
            try {
              $sw = [Diagnostics.Stopwatch]::StartNew()
              $task = $client.ConnectAsync($A.host, [int]$A.port)
              if ($task.Wait(3000) -and $client.Connected) { "TCP $($A.host):$($A.port) open ($($sw.ElapsedMilliseconds) ms)" }
              else { "TCP $($A.host):$($A.port) no answer within 3 s" }
            } catch { "TCP $($A.host):$($A.port) failed: $($_.Exception.GetBaseException().Message)" }
            finally { $client.Dispose() }
            """),

        new("sample", "Samples a process every few seconds: CPU %, memory, threads, handles, disk I/O. Long runs: use /api/diag/start.",
            [
                new("pid", DiagParamKind.Int, "Process id (or use 'name').", Min: 0),
                new("name", DiagParamKind.String, "Process name without .exe; all processes with this name are summed."),
                new("seconds", DiagParamKind.Int, "Total duration.", Default: 10, Min: 1, Max: 3600),
                new("interval", DiagParamKind.Int, "Seconds between samples.", Default: 2, Min: 1, Max: 300),
            ],
            """
            if ($null -eq $A.pid -and -not $A.name) { throw "Give 'pid' or 'name'." }
            function Snap {
              $p = if ($null -ne $A.pid) { Get-CimInstance Win32_Process -Filter "ProcessId=$([int]$A.pid)" }
                   else { Get-CimInstance Win32_Process | Where-Object { $_.Name -eq ($A.name + '.exe') -or $_.Name -eq $A.name } }
              $p = @($p)
              if ($p.Count -eq 0) { return $null }
              [pscustomobject]@{
                Cpu100ns = ($p | Measure-Object -Property KernelModeTime, UserModeTime -Sum | Measure-Object -Property Sum -Sum).Sum
                Ws = ($p | Measure-Object WorkingSetSize -Sum).Sum; Priv = ($p | Measure-Object PrivatePageCount -Sum).Sum
                Threads = ($p | Measure-Object ThreadCount -Sum).Sum; Handles = ($p | Measure-Object HandleCount -Sum).Sum
                Read = ($p | Measure-Object ReadTransferCount -Sum).Sum; Write = ($p | Measure-Object WriteTransferCount -Sum).Sum
                Count = $p.Count; At = Get-Date
              }
            }
            $cores = [Environment]::ProcessorCount
            $prev = Snap
            if (-not $prev) { 'Process not found.'; return }
            $end = (Get-Date).AddSeconds($A.seconds)
            'Time      Procs  CPU%   WS_MB  Priv_MB  Threads  Handles  ReadKB/s  WriteKB/s'
            while ((Get-Date) -lt $end) {
              Start-Sleep -Seconds $A.interval
              $now = Snap
              if (-not $now) { 'Process ended.'; break }
              $dt = ($now.At - $prev.At).TotalSeconds
              $cpu = [math]::Round(($now.Cpu100ns - $prev.Cpu100ns) / 1e7 / $dt / $cores * 100, 1)
              '{0:HH:mm:ss}  {1,5}  {2,5}  {3,6}  {4,7}  {5,7}  {6,7}  {7,8}  {8,9}' -f $now.At, $now.Count, $cpu,
                (Mb $now.Ws), (Mb $now.Priv), $now.Threads, $now.Handles,
                [math]::Round(($now.Read - $prev.Read) / 1KB / $dt), [math]::Round(($now.Write - $prev.Write) / 1KB / $dt)
              $prev = $now
            }
            """, Long: true),

        new("files", "Lists files in a folder (optionally recursive), newest first.",
            [
                new("path", DiagParamKind.String, "Folder.", Required: true),
                new("pattern", DiagParamKind.String, "File name pattern.", Default: "*", MaxLength: 200),
                new("recurse", DiagParamKind.Bool, "Include subfolders.", Default: false),
                new("newerThanHours", DiagParamKind.Int, "Only files changed in the last N hours.", Min: 1, Max: 24 * 3650),
                new("max", DiagParamKind.Int, "Maximum number of files.", Default: 200, Min: 1, Max: 5000),
            ],
            """
            $f = Get-ChildItem -LiteralPath $A.path -Filter $A.pattern -File -Recurse:$A.recurse -Force -ErrorAction SilentlyContinue
            if ($A.newerThanHours) { $since = (Get-Date).AddHours(-$A.newerThanHours); $f = $f | Where-Object LastWriteTime -ge $since }
            Show ($f | Sort-Object LastWriteTime -Descending | Select-Object -First $A.max -Property @{ n = 'Modified'; e = { $_.LastWriteTime.ToString('yyyy-MM-dd HH:mm:ss') } }, @{ n = 'SizeKB'; e = { [math]::Round($_.Length / 1KB, 1) } }, FullName)
            """),

        new("search", "Searches text (regular expression) in a file or in files of a folder, like grep.",
            [
                new("path", DiagParamKind.String, "File or folder.", Required: true),
                new("regex", DiagParamKind.String, "Regular expression (case-insensitive).", Required: true),
                new("pattern", DiagParamKind.String, "File name pattern when 'path' is a folder.", Default: "*", MaxLength: 200),
                new("recurse", DiagParamKind.Bool, "Include subfolders.", Default: false),
                new("newerThanHours", DiagParamKind.Int, "Only files changed in the last N hours.", Min: 1, Max: 24 * 3650),
                new("context", DiagParamKind.Int, "Lines of context before and after each match.", Default: 0, Min: 0, Max: 10),
                new("max", DiagParamKind.Int, "Maximum number of matches.", Default: 200, Min: 1, Max: 5000),
                new("encoding", DiagParamKind.Choice, "File encoding when the file has no BOM.", Default: "utf8",
                    Choices: ["utf8", "default", "oem", "unicode"]),
            ],
            """
            if (Test-Path -LiteralPath $A.path -PathType Container) {
              $files = Get-ChildItem -LiteralPath $A.path -Filter $A.pattern -File -Recurse:$A.recurse -Force -ErrorAction SilentlyContinue
            } else { $files = @(Get-Item -LiteralPath $A.path -Force) }
            if ($A.newerThanHours) { $since = (Get-Date).AddHours(-$A.newerThanHours); $files = $files | Where-Object LastWriteTime -ge $since }
            $n = 0
            foreach ($file in ($files | Sort-Object LastWriteTime)) {
              $hits = Select-String -LiteralPath $file.FullName -Pattern $A.regex -Context $A.context, $A.context -Encoding $A.encoding -ErrorAction SilentlyContinue
              foreach ($h in $hits) {
                if ($n -ge $A.max) { "... more matches, raise 'max' or narrow the search"; return }
                foreach ($l in $h.Context.PreContext) { "$($file.FullName)-  $l" }
                "$($file.FullName):$($h.LineNumber): $($h.Line)"
                foreach ($l in $h.Context.PostContext) { "$($file.FullName)-  $l" }
                if ($A.context -gt 0) { '--' }
                $n++
              }
            }
            if ($n -eq 0) { 'No matches.' }
            """),

        new("tail", "Last lines of a text file (logs).",
            [
                new("path", DiagParamKind.String, "File.", Required: true),
                new("lines", DiagParamKind.Int, "Number of lines.", Default: 200, Min: 1, Max: 20000),
                new("encoding", DiagParamKind.Choice, "File encoding when the file has no BOM.", Default: "utf8",
                    Choices: ["utf8", "default", "oem", "unicode"]),
            ],
            """
            Get-Content -LiteralPath $A.path -Tail $A.lines -Encoding $A.encoding
            """),

        new("versions", "File and product versions of .dll/.exe files in a folder.",
            [
                new("path", DiagParamKind.String, "Folder.", Required: true),
                new("pattern", DiagParamKind.String, "File name pattern.", Default: "*.dll", MaxLength: 200),
                new("recurse", DiagParamKind.Bool, "Include subfolders.", Default: false),
            ],
            """
            Show (Get-ChildItem -LiteralPath $A.path -Filter $A.pattern -File -Recurse:$A.recurse -Force -ErrorAction SilentlyContinue |
              Sort-Object FullName | Select-Object -First 2000 Name,
                @{ n = 'FileVersion'; e = { $_.VersionInfo.FileVersion } }, @{ n = 'ProductVersion'; e = { $_.VersionInfo.ProductVersion } },
                @{ n = 'Modified'; e = { $_.LastWriteTime.ToString('yyyy-MM-dd HH:mm') } }, @{ n = 'SizeKB'; e = { [math]::Round($_.Length / 1KB) } }, DirectoryName)
            """),

        new("http-get", "HTTP GET to a service on this computer only (localhost / 127.0.0.1), e.g. Consul KV or a health check.",
            [
                new("url", DiagParamKind.String, "http(s)://localhost:port/... or http(s)://127.0.0.1:port/...", Required: true, MaxLength: 2000),
            ],
            """
            try {
              $r = Invoke-WebRequest -Uri $A.url -Method Get -UseBasicParsing -TimeoutSec 15 -MaximumRedirection 0
              "HTTP $($r.StatusCode)"
              $r.Content
            } catch {
              $resp = $_.Exception.Response
              if ($resp) { "HTTP $([int]$resp.StatusCode)"; try { (New-Object IO.StreamReader($resp.GetResponseStream())).ReadToEnd() } catch { } }
              else { "Failed: $($_.Exception.Message)" }
            }
            """),

        new("printers", "Printers, their ports and queued print jobs.",
            [],
            """
            Show (Get-Printer | Select-Object Name, DriverName, PortName, PrinterStatus, Shared, Type)
            'Ports:'
            Show (Get-PrinterPort | Select-Object Name, PrinterHostAddress, PortNumber, Description)
            'Print jobs:'
            Show (Get-Printer | ForEach-Object { Get-PrintJob -PrinterName $_.Name -ErrorAction SilentlyContinue } |
              Select-Object PrinterName, Id, DocumentName, UserName, JobStatus, SubmittedTime, TotalPages, Size)
            """),

        new("tasks", "Scheduled tasks with state, last run time and result, next run and action.",
            [
                new("name", DiagParamKind.String, "Task name filter, wildcards allowed. Empty = all outside \\Microsoft\\."),
            ],
            """
            $t = Get-ScheduledTask
            if ($A.name) { $t = $t | Where-Object TaskName -like $A.name } else { $t = $t | Where-Object TaskPath -notlike '\Microsoft\*' }
            Show ($t | ForEach-Object {
              $i = $_ | Get-ScheduledTaskInfo -ErrorAction SilentlyContinue
              [pscustomobject]@{ Task = $_.TaskPath + $_.TaskName; State = $_.State; LastRun = $i.LastRunTime; LastResult = $i.LastTaskResult; NextRun = $i.NextRunTime
                Action = (($_.Actions | ForEach-Object { "$($_.Execute) $($_.Arguments)".Trim() }) -join ' ; ') } })
            """),

        new("software", "Installed programs (from the uninstall registry keys).",
            [
                new("name", DiagParamKind.String, "Name filter, wildcards allowed (e.g. '*SQL*'). Empty = all."),
            ],
            """
            $keys = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*'
            $s = Get-ItemProperty $keys -ErrorAction SilentlyContinue | Where-Object DisplayName
            if ($A.name) { $s = $s | Where-Object DisplayName -like $A.name }
            Show ($s | Sort-Object DisplayName | Select-Object DisplayName, DisplayVersion, Publisher, InstallDate -Unique)
            """),

        new("firewall", "Windows Firewall rules by name or by local port.",
            [
                new("name", DiagParamKind.String, "Rule display name filter, wildcards allowed."),
                new("port", DiagParamKind.Int, "Local port the rule opens.", Min: 1, Max: 65535),
            ],
            """
            if ($A.port) {
              $rules = Get-NetFirewallPortFilter | Where-Object { $_.LocalPort -contains [string]$A.port } | Get-NetFirewallRule
            } elseif ($A.name) { $rules = Get-NetFirewallRule -DisplayName $A.name -ErrorAction SilentlyContinue }
            else { throw "Give 'name' or 'port'." }
            Show ($rules | Select-Object -First 200 DisplayName, Enabled, Direction, Action, Profile,
              @{ n = 'Ports'; e = { ($_ | Get-NetFirewallPortFilter).LocalPort -join ',' } },
              @{ n = 'Program'; e = { ($_ | Get-NetFirewallApplicationFilter).Program } })
            """),

        new("cpu-profile", "Records a CPU + .NET profile with the built-in Windows Performance Recorder (needs admin). Writes an .etl to %TEMP%\\avh-diag - fetch it with /api/fs/download. Only via /api/diag/start. Leaves another WPR recording alone (refuses to run).",
            [
                new("seconds", DiagParamKind.Int, "Recording length.", Default: 30, Min: 5, Max: 120),
            ],
            CpuProfileMarker + RefuseWhileCpuProfileRuns + CancelOrphanedCpuProfile + """
            $dir = Split-Path -Parent $marker
            New-Item -ItemType Directory -Force -Path $dir | Out-Null
            $file = Join-Path $dir ('cpu-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.etl')
            # wpr -start sam odmawia, gdy trwa inne nagrywanie - bez parsowania (zlokalizowanego) tekstu -status.
            $started = wpr.exe -start CPU -start DotNET 2>&1 | Out-String
            if ($LASTEXITCODE -ne 0) { throw "wpr -start failed ($LASTEXITCODE) - another WPR recording may be running (left alone) or the process is not elevated (admin): $started" }
            Set-Content -LiteralPath $marker -Value $PID
            try { Start-Sleep -Seconds $A.seconds }
            finally {
              wpr.exe -stop $file
              if ($LASTEXITCODE -ne 0) { wpr.exe -cancel 2>$null | Out-Null }
              Remove-Item -LiteralPath $marker -Force
            }
            if (Test-Path -LiteralPath $file) { "Saved: $file ($([math]::Round((Get-Item -LiteralPath $file).Length / 1MB, 1)) MB)" }
            """, Long: true, BackgroundOnly: true, AfterExit: CpuProfileMarker + CancelOrphanedCpuProfile),
    ];

    public static DiagTool? Find(string? name) =>
        All.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Sprawdza argumenty wedlug opisu narzedzia i uzupelnia domyslne. Nieznany parametr to blad -
    /// lepiej powiedziec agentowi wprost, niz po cichu zignorowac literowke.
    /// </summary>
    public static (JsonObject? Args, string? Error) Validate(DiagTool tool, JsonObject? given)
    {
        var args = new JsonObject();
        given ??= [];

        foreach (var key in given.Select(p => p.Key))
            if (!tool.Params.Any(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase)))
                return (null, $"Unknown argument '{key}' for tool '{tool.Name}'. Known: {string.Join(", ", tool.Params.Select(p => p.Name))}.");

        foreach (var p in tool.Params)
        {
            var node = given.FirstOrDefault(kv => string.Equals(kv.Key, p.Name, StringComparison.OrdinalIgnoreCase)).Value;
            var isEmpty = node is null || (node is JsonValue v && v.TryGetValue<string>(out var s) && string.IsNullOrWhiteSpace(s));

            if (isEmpty)
            {
                if (p.Required) return (null, $"Argument '{p.Name}' is required.");
                args[p.Name] = p.Default is null ? null : JsonValue.Create(p.Default);
                continue;
            }

            switch (p.Kind)
            {
                case DiagParamKind.Int:
                    if (!TryInt(node!, out var i)) return (null, $"Argument '{p.Name}' must be a whole number.");
                    if (i < p.Min || i > p.Max) return (null, $"Argument '{p.Name}' must be between {p.Min} and {p.Max}.");
                    args[p.Name] = i;
                    break;
                case DiagParamKind.Bool:
                    if (!TryBool(node!, out var b)) return (null, $"Argument '{p.Name}' must be true or false.");
                    args[p.Name] = b;
                    break;
                case DiagParamKind.Choice:
                    var choice = Text(node!);
                    var match = p.Choices!.FirstOrDefault(c => string.Equals(c, choice, StringComparison.OrdinalIgnoreCase));
                    if (match is null) return (null, $"Argument '{p.Name}' must be one of: {string.Join(", ", p.Choices!)}.");
                    args[p.Name] = match;
                    break;
                default:
                    var text = Text(node!);
                    if (text.Length > p.MaxLength) return (null, $"Argument '{p.Name}' is too long (max {p.MaxLength}).");
                    if (text.Contains('\0')) return (null, $"Argument '{p.Name}' contains a NUL character.");
                    args[p.Name] = text;
                    break;
            }
        }

        if (tool.Name == "http-get" && !IsLocalUrl(args["url"]!.GetValue<string>()))
            return (null, "http-get only reaches this computer: the URL must be http(s)://localhost, 127.0.0.1 or [::1].");

        return (args, null);
    }

    /// <summary>Tylko ta maszyna - narzedzie nie moze sluzyc do wysylania czegokolwiek na zewnatrz.</summary>
    internal static bool IsLocalUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && string.IsNullOrEmpty(uri.UserInfo)
        && (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host == "127.0.0.1" || uri.Host == "[::1]");

    /// <summary>Skrypt do uruchomienia: preambula + argumenty jako base64 (same znaki [A-Za-z0-9+/=]) + cialo.</summary>
    public static string BuildScript(DiagTool tool, JsonObject args)
    {
        var json = args.ToJsonString();
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        return Prelude.Replace("{{ARGS}}", b64) + tool.Body;
    }

    private static string Text(JsonNode node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node.ToJsonString();

    private static bool TryInt(JsonNode node, out int value)
    {
        value = 0;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<int>(out value)) return true;
        if (v.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) { value = (int)l; return true; }
        if (v.TryGetValue<double>(out var d) && d == Math.Floor(d) && d is >= int.MinValue and <= int.MaxValue) { value = (int)d; return true; }
        return v.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryBool(JsonNode node, out bool value)
    {
        value = false;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<bool>(out value)) return true;
        return v.TryGetValue<string>(out var s) && bool.TryParse(s, out value);
    }

    /// <summary>Opis narzedzi dla /api/diag/tools i /api/help.</summary>
    public static object Describe() => All.Select(t => new
    {
        name = t.Name,
        summary = t.Summary,
        longRunning = t.Long,
        backgroundOnly = t.BackgroundOnly,
        args = t.Params.Select(p => new
        {
            name = p.Name,
            type = p.Kind switch { DiagParamKind.Int => "int", DiagParamKind.Bool => "bool", DiagParamKind.Choice => "choice", _ => "string" },
            required = p.Required,
            @default = p.Default,
            min = p.Kind == DiagParamKind.Int && p.Min != int.MinValue ? p.Min : (int?)null,
            max = p.Kind == DiagParamKind.Int && p.Max != int.MaxValue ? p.Max : (int?)null,
            choices = p.Choices,
            help = p.Help,
        }),
    });

    internal static string JsonText(object value) => JsonSerializer.Serialize(value);
}
