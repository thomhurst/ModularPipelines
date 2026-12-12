function Invoke-WindowsStartupProbe {
    param(
        [string]$FilePath,
        [string[]]$Arguments,
        [int]$TimeoutSeconds = 10
    )

    $process = [Diagnostics.Process]::new()
    $process.StartInfo.FileName = $FilePath
    $process.StartInfo.UseShellExecute = $false
    $process.StartInfo.CreateNoWindow = $true
    foreach ($argument in $Arguments) {
        $process.StartInfo.ArgumentList.Add($argument)
    }

    $timer = [Diagnostics.Stopwatch]::StartNew()
    $exitCode = 126
    $errorType = $null
    $sessionId = $null
    try {
        if ($process.Start()) {
            # A child that fails DLL initialization exits within milliseconds; its session may be unreadable.
            try { $sessionId = $process.SessionId } catch { }
            if ($process.WaitForExit($TimeoutSeconds * 1000)) {
                $exitCode = $process.ExitCode
            }
            else {
                $exitCode = 124
                $process.Kill($true)
                $null = $process.WaitForExit(1000)
            }
        }
    }
    catch {
        # Exception messages may contain arbitrary arguments or paths.
        $errorType = $_.Exception.GetType().FullName
    }
    finally {
        $process.Dispose()
    }

    [pscustomobject]@{
        Executable = [IO.Path]::GetFileName($FilePath)
        ExitCode = $exitCode
        ErrorType = $errorType
        SessionId = $sessionId
        ElapsedMilliseconds = $timer.ElapsedMilliseconds
    }
}

function ConvertTo-WindowsStartupEvent {
    param($Record, [string]$LogName)

    $data = [ordered]@{}
    $xml = [xml]$Record.ToXml()
    foreach ($item in $xml.Event.EventData.Data) {
        if ($item.Name -in @('AppName', 'AppVersion', 'ModuleName', 'ModuleVersion', 'ExceptionCode', 'ProcessId')) {
            $data[$item.Name] = $item.InnerText
        }
    }
    [pscustomobject]@{
        Log = $LogName
        Provider = $Record.ProviderName
        Id = $Record.Id
        Level = $Record.Level
        TimeCreated = $Record.TimeCreated
        Data = $data
    }
}

function Write-WindowsStartupSnapshot {
    param([string]$Phase, [switch]$IncludeEvents)

    Write-Output "Windows startup snapshot: $Phase at $([DateTimeOffset]::UtcNow.ToString('O'))"
    # No environment, command lines, paths, or arbitrary event messages are collected.
    $processes = @(Get-Process)
    Write-Output "Process count: $($processes.Count); total handles: $(($processes | Measure-Object Handles -Sum).Sum)"
    try {
        $processes | Where-Object ProcessName -Match '^(conhost|OpenConsole|pwsh|dotnet|MSBuild|VBCSCompiler|Runner\.(Worker|Listener))$' |
            Select-Object Id, ProcessName, SessionId, Handles, WorkingSet64 |
            ConvertTo-Json -Compress | Write-Output
        # Recorded after every phase, so a failure can be compared with the earlier baselines.
        if ($IsWindows) { Write-WindowsSessionState -Processes $processes }
    }
    finally {
        foreach ($process in $processes) { $process.Dispose() }
    }

    if (-not $IsWindows -or -not $IncludeEvents) {
        return
    }

    foreach ($logName in @('Application', 'System')) {
        Write-WindowsStartupEvents -LogName $logName -Label 'startup-failure' -MaxRecords 20 `
            -Filter '*[System[(EventID=1000 or EventID=1001 or EventID=26 or EventID=243 or EventID=2004) and TimeCreated[timediff(@SystemTime) <= 120000]]]'
        # Unfiltered, so an unanticipated provider or event ID is still visible.
        Write-WindowsStartupEvents -LogName $logName -Label 'recent' -MaxRecords 10 `
            -Filter '*[System[TimeCreated[timediff(@SystemTime) <= 120000]]]'
    }
}

function Write-WindowsStartupEvents {
    param([string]$LogName, [string]$Label, [string]$Filter, [int]$MaxRecords)

    $reader = $null
    $count = 0
    try {
        # Bound both the history and record count. ReadEvent also has a deadline.
        $query = [Diagnostics.Eventing.Reader.EventLogQuery]::new(
            $LogName, [Diagnostics.Eventing.Reader.PathType]::LogName, $Filter)
        $query.ReverseDirection = $true
        $reader = [Diagnostics.Eventing.Reader.EventLogReader]::new($query)
        for (; $count -lt $MaxRecords; $count++) {
            $record = $reader.ReadEvent([TimeSpan]::FromSeconds(1))
            if ($null -eq $record) { break }
            try {
                ConvertTo-WindowsStartupEvent -Record $record -LogName $LogName |
                    ConvertTo-Json -Depth 4 -Compress | Write-Output
            }
            finally {
                $record.Dispose()
            }
        }
        # An explicit count distinguishes "no records" from lost output.
        Write-Output "Windows events ($Label, $LogName): $count record(s)"
    }
    catch {
        Write-Output "Windows event collection unavailable: $LogName ($Label, $($_.Exception.GetType().FullName))"
    }
    finally {
        if ($null -ne $reader) { $reader.Dispose() }
    }
}

function Initialize-WindowsSessionType {
    if (-not ('ModularPipelinesCi.WindowsSession' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace ModularPipelinesCi
{
    public static class WindowsSession
    {
        private const int UoiName = 2;
        private static readonly IntPtr GrGlobal = new IntPtr(-2);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetProcessWindowStation();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetThreadDesktop(uint threadId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder info, int length, out int needed);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetGuiResources(IntPtr process, uint flags);

        public static string WindowStation() { return ObjectName(GetProcessWindowStation()); }

        public static string Desktop() { return ObjectName(GetThreadDesktop(GetCurrentThreadId())); }

        // Flags: 0 GDI objects, 1 USER objects, 2 GDI peak, 4 USER peak.
        public static uint SessionGuiObjects(uint flags) { return GetGuiResources(GrGlobal, flags); }

        public static uint ProcessGuiObjects(IntPtr process, uint flags) { return GetGuiResources(process, flags); }

        private static string ObjectName(IntPtr handle)
        {
            if (handle == IntPtr.Zero) { return null; }
            var name = new StringBuilder(256);
            int needed;
            return GetUserObjectInformation(handle, UoiName, name, name.Capacity * 2, out needed) ? name.ToString() : null;
        }
    }
}
'@
    }
}

function Get-WindowsSessionState {
    Initialize-WindowsSessionType
    # Only the SharedSection sizes (KB): system-wide, interactive desktop, non-interactive desktop heap.
    $subsystem = (Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\SubSystems' -Name Windows -ErrorAction SilentlyContinue).Windows
    $sharedSection = if ($subsystem -match 'SharedSection=([\d,]+)') { $Matches[1] } else { $null }
    $type = [ModularPipelinesCi.WindowsSession]
    [pscustomobject]@{
        SessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
        WindowStation = $type::WindowStation()
        Desktop = $type::Desktop()
        SessionUserObjects = $type::SessionGuiObjects(1)
        SessionUserObjectsPeak = $type::SessionGuiObjects(4)
        SessionGdiObjects = $type::SessionGuiObjects(0)
        SessionGdiObjectsPeak = $type::SessionGuiObjects(2)
        SharedSection = $sharedSection
    }
}

function Write-WindowsSessionState {
    param([Diagnostics.Process[]]$Processes)

    try {
        $state = Get-WindowsSessionState
        $state | ConvertTo-Json -Compress | Write-Output
        # The largest USER object holders in this session, the usual desktop heap consumers.
        $Processes | Where-Object SessionId -EQ $state.SessionId | ForEach-Object {
            try {
                [pscustomobject]@{
                    Id = $_.Id
                    ProcessName = $_.ProcessName
                    UserObjects = [ModularPipelinesCi.WindowsSession]::ProcessGuiObjects($_.Handle, 1)
                    GdiObjects = [ModularPipelinesCi.WindowsSession]::ProcessGuiObjects($_.Handle, 0)
                }
            }
            catch { }
        } | Sort-Object UserObjects -Descending | Select-Object -First 5 |
            ConvertTo-Json -Compress | Write-Output
    }
    catch {
        Write-Output "Windows session state unavailable: $($_.Exception.GetType().FullName)"
    }
}

function Invoke-WindowsStartupFollowUpProbes {
    param(
        [string]$FilePath,
        [string[]]$Arguments,
        [int]$TimeoutSeconds = 10,
        [int]$DelayMilliseconds = 2000
    )

    # A native shell separates a general process-initialization fault from one specific to the probe.
    if ($IsWindows -and $env:ComSpec) {
        [pscustomobject]@{
            Probe = 'native-shell'
            Result = Invoke-WindowsStartupProbe -FilePath $env:ComSpec -Arguments @('/d', '/c', 'exit 0') -TimeoutSeconds $TimeoutSeconds
        }
    }

    # Repeating after a delay shows whether the fault is momentary or persists in this session.
    Start-Sleep -Milliseconds $DelayMilliseconds
    [pscustomobject]@{
        Probe = 'repeat-after-delay'
        DelayMilliseconds = $DelayMilliseconds
        Result = Invoke-WindowsStartupProbe -FilePath $FilePath -Arguments $Arguments -TimeoutSeconds $TimeoutSeconds
    }
}
