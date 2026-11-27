param(
    [string]$AppPath = '',
    [string]$FixturePath = '',
    [string]$EvidenceDirectory = '',
    [ValidateSet('Console', 'File')][string]$LogSource = 'Console',
    [switch]$AllowInteractiveTests
)

$ErrorActionPreference = 'Stop'
if (!$AllowInteractiveTests) {
    throw 'ForegroundSafety: This check needs explicit approval for a separate Windows PC or unattended runner.'
}
if (!$IsWindows) { throw 'Run this check with PowerShell 7 on the approved Windows runner.' }

$repository = Split-Path -Parent $PSScriptRoot
if (!$AppPath) { $AppPath = Join-Path $repository 'local-data/release/TogetherServer.exe' }
if (!$FixturePath) {
    $FixturePath = Join-Path $repository 'src/TogetherServer.Fixture/bin/Release/net10.0/TogetherServer.Fixture.exe'
}
if (!(Test-Path -LiteralPath $AppPath -PathType Leaf) -or !(Test-Path -LiteralPath $FixturePath -PathType Leaf)) {
    throw 'Build the packaged app and TogetherServer.Fixture before running this check.'
}

$caseId = [guid]::NewGuid().ToString('N')
$caseRoot = Join-Path $repository "local-data/custom-template-host-smoke/$caseId"
$stateRoot = Join-Path $caseRoot 'state'
$working = Join-Path $caseRoot 'synthetic working folder'
$save = Join-Path $caseRoot 'separate synthetic save'
$fixtureDirectory = Join-Path $caseRoot 'fixture application'
foreach ($directory in @($stateRoot, $working, $save, $fixtureDirectory)) {
    [IO.Directory]::CreateDirectory($directory) | Out-Null
}
# The unique images distinguish test processes from other copies on the approved machine.
$app = Join-Path $caseRoot 'TogetherServer.exe'
Copy-Item -LiteralPath $AppPath -Destination $app
$fixtureSource = Get-Item -LiteralPath $FixturePath
foreach ($suffix in @('.exe', '.dll', '.deps.json', '.runtimeconfig.json')) {
    $part = Join-Path $fixtureSource.DirectoryName ($fixtureSource.BaseName + $suffix)
    Copy-Item -LiteralPath $part -Destination $fixtureDirectory
}
$fixture = Join-Path $fixtureDirectory $fixtureSource.Name
$nonce = [guid]::NewGuid().ToString('N')
$mode = $LogSource.ToLowerInvariant()
$expectedStream = if ($LogSource -eq 'File') { 'File' } else { 'Stdout' }
[IO.File]::WriteAllText((Join-Path $working '.synthetic-custom-template'), $nonce)
if ($LogSource -eq 'File') {
    [IO.Directory]::CreateDirectory((Join-Path $working 'logs')) | Out-Null
    [IO.Directory]::CreateDirectory((Join-Path $save 'logs')) | Out-Null
    [IO.File]::WriteAllLines((Join-Path $working 'logs/fixture.log'), [string[]]@('synthetic pre-run file bytes'))
    [IO.File]::WriteAllLines((Join-Path $save 'logs/fixture.log'), [string[]]@('synthetic save folder decoy'))
}

function Find-FreePort([int]$Minimum, [int]$Maximum) {
    $used = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners().Port
    for ($attempt = 0; $attempt -lt 100; $attempt++) {
        $candidate = Get-Random -Minimum $Minimum -Maximum $Maximum
        if ($candidate -notin $used) { return $candidate }
    }
    throw 'No free TCP port was found in the test range.'
}

$port = Find-FreePort 51000 59000
$gamePort = Find-FreePort 35000 45000
$baseUrl = "http://127.0.0.1:$port"
$headers = @{ Origin = $baseUrl; 'X-TogetherServer-Local' = '1' }
$profileId = [guid]::NewGuid()
$profileRoute = "/api/local/profiles/$profileId"
$ownedApps = [Collections.Generic.List[Diagnostics.Process]]::new()
$steps = [Collections.Generic.List[string]]::new()
$cleanupFailures = [Collections.Generic.List[string]]::new()
$gameProcess = $null
$captureProcess = $null
$run = $null
$failure = $null
$stage = 'launch-first-host'
$evidence = [ordered]@{ schemaVersion = 1; logSource = $LogSource; checks = $steps; result = 'Failed' }

function Require([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}

function Invoke-HostApi([string]$Route, [string]$Method = 'Get', $Payload = $null, [int]$Timeout = 5) {
    $request = @{
        Uri = "$baseUrl$Route"; Method = $Method; Headers = $headers
        NoProxy = $true; MaximumRedirection = 0; TimeoutSec = $Timeout
    }
    if ($null -ne $Payload) {
        $request.ContentType = 'application/json'
        $request.Body = $Payload | ConvertTo-Json -Depth 12 -Compress
    }
    Invoke-RestMethod @request
}

function Start-OwnedHost([string]$Label) {
    $overrides = @{
        TOGETHERSERVER_DATA_DIR = $stateRoot
        TOGETHERSERVER_ENABLE_FIXTURE_DRIVER = $null
        DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $caseRoot 'bundle'
    }
    $previous = @{}
    try {
        foreach ($name in $overrides.Keys) {
            $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
            [Environment]::SetEnvironmentVariable($name, $overrides[$name], 'Process')
        }
        $start = @{
            FilePath = $app; ArgumentList = @('--host', '--port', "$port"); WorkingDirectory = $caseRoot
            WindowStyle = 'Hidden'; PassThru = $true
            RedirectStandardOutput = Join-Path $caseRoot "$Label.stdout.txt"
            RedirectStandardError = Join-Path $caseRoot "$Label.stderr.txt"
        }
        $process = Start-Process @start
        $ownedApps.Add($process)
        $null = $process.SafeHandle
        return $process
    }
    finally {
        foreach ($name in $previous.Keys) {
            [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process')
        }
    }
}

function Wait-ForHost([Diagnostics.Process]$Process) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed.TotalSeconds -lt 30) {
        Require (!$Process.HasExited) 'The disposable Host exited before it served HTTP.'
        $instance = $null
        try { $instance = Invoke-HostApi '/api/local/instance' -Timeout 2 }
        catch { Start-Sleep -Milliseconds 150 }
        if ($null -eq $instance) { continue }
        $matches = $instance.dataRoot -ieq $stateRoot -and $instance.localPort -eq $port -and
            !$instance.isStaging -and !$instance.isDemo -and !$Process.HasExited -and $Process.MainModule.FileName -ieq $app
        Require $matches 'The loopback API does not belong to the disposable candidate.'
        $window = Invoke-HostApi '/api/local/window'
        Require (!$window.available -and !$window.visible) 'The candidate unexpectedly created a desktop window.'
        $companion = Invoke-HostApi '/api/local/companion'
        Require (!$companion.listenerActive) 'A companion listener opened during the loopback-only smoke test.'
        return
    }
    throw 'The disposable Host never became reachable over loopback.'
}

function Read-RecordedRun {
    $path = Join-Path $stateRoot 'runs.json'
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { return }
    Require ((Get-Item -LiteralPath $path).Length -le 128KB) 'The disposable run record exceeds its evidence bound.'
    $records = @(Get-Content -LiteralPath $path -Raw | ConvertFrom-Json |
        Where-Object { $_.profileId -eq "$profileId" })
    Require ($records.Count -le 1) 'More than one run record points to the synthetic profile.'
    if ($records.Count -eq 1) { return $records[0] }
}

function Find-ExactProcess([int]$ProcessId, [long]$StartedUtcTicks, [string]$ExpectedPath) {
    Require ($ProcessId -gt 0 -and $ProcessId -ne $PID -and $StartedUtcTicks -gt 0) 'The recorded identity is incomplete.'
    $process = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
    if ($null -eq $process) { return }
    try {
        $null = $process.SafeHandle
        if ($process.HasExited -or $process.StartTime.ToUniversalTime().Ticks -ne $StartedUtcTicks) {
            $process.Dispose()
            return
        }
        Require ($process.MainModule.FileName -ieq $ExpectedPath) 'The recorded process image did not match the disposable copy.'
        return $process
    }
    catch {
        $process.Dispose()
        throw
    }
}

function Stop-OwnedProcess([Diagnostics.Process]$Process, [string]$ExpectedPath) {
    if ($null -eq $Process -or $Process.HasExited) { return }
    $null = $Process.SafeHandle
    $matches = $Process.Id -ne $PID -and $Process.MainModule.FileName -ieq $ExpectedPath
    Require $matches 'Cleanup refused a process outside the disposable executable paths.'
    $Process.Kill()
    Require ($Process.WaitForExit(8000)) 'The exact disposable process did not exit.'
}

function Wait-ForLogs([guid]$Operation, [hashtable]$Expected) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $result = $null
    while ($clock.Elapsed.TotalSeconds -lt 12) {
        $result = Invoke-HostApi "$profileRoute/logs?limit=24"
        if ($result.ok -and $result.sourceState -eq 'Active' -and $result.runId -eq $Operation.ToString('N')) {
            $missing = @($Expected.Keys | Where-Object {
                $message = $_
                !($result.records | Where-Object { $_.message -ceq $message -and $_.stream -ceq $Expected[$message] })
            })
            if (!$missing.Count) { return $result }
        }
        Start-Sleep -Milliseconds 150
    }
    throw "Expected synthetic output was missing from the exact active run ($($result.code))."
}

function Read-DiagnosticTail([string]$Label) {
    $path = Join-Path $caseRoot "$Label.stderr.txt"
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { return '' }
    $stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
    try {
        $buffer = [byte[]]::new([Math]::Min(4096L, $stream.Length))
        $stream.Position = $stream.Length - $buffer.Length
        $read = $stream.Read($buffer, 0, $buffer.Length)
        return [Text.Encoding]::UTF8.GetString($buffer, 0, $read).Replace($caseRoot, '<disposable-root>')
    }
    finally { $stream.Dispose() }
}

try {
    $first = Start-OwnedHost 'first'
    Wait-ForHost $first
    $evidence.firstHostPid = $first.Id

    $stage = 'save-and-start-bound-template'
    $template = @{
        schemaVersion = 1; id = 'packaged-custom-smoke'; revision = '1'; name = 'Synthetic executable fixture'
        arguments = @('--synthetic-template-console', '{worldId}', $nonce, $mode)
        defaultGamePort = $gamePort; primaryProtocol = 'TCP'; additionalPorts = @()
        logSource = $LogSource; commandTransport = 'Stdin'; stopCommand = 'fixture stop'; statusProtocol = 'None'
    }
    if ($LogSource -eq 'File') { $template.logFile = 'logs/fixture.log' }
    $profile = @{
        id = $profileId; kind = 'Custom'; name = $template.name; serverName = $template.name
        worldId = 'Synthetic World With Spaces'; worldSource = 'Existing'; worldDirectory = $save
        executablePath = $fixture; gamePort = $gamePort
        customExecutable = @{ template = $template; workingDirectory = $working }
    }
    $settings = @{
        profiles = @($profile); autoShutdownEnabled = $true; idleMinutes = 1
        companionListeningEnabled = $false; remoteControlsEnabled = $false
    }
    $saved = Invoke-HostApi '/api/local/settings' Put $settings
    $isolated = $saved.ok -and !$saved.snapshot.settings.companionListeningEnabled -and !$saved.snapshot.settings.remoteControlsEnabled
    Require $isolated "The isolated template settings were rejected ($($saved.code))."
    $started = Invoke-HostApi "$profileRoute/start" Post -Timeout 35
    $run = Read-RecordedRun
    Require ($started.ok -and $started.code -eq 'CustomExecutableStarting' -and $null -ne $run) "Template Start failed ($($started.code))."
    $operation = [guid]$run.operationId
    $distinct = $operation -ne [guid]::Empty -and $run.processId -ne $run.consoleCaptureProcessId -and
        $run.processId -ne $first.Id -and $run.consoleCaptureProcessId -ne $first.Id -and
        $run.executablePath -ieq $fixture -and $run.consoleCaptureExecutablePath -ieq $app
    Require $distinct 'The game and helper were not distinct disposable processes.'
    $gameProcess = Find-ExactProcess $run.processId $run.startTimeUtcTicks $fixture
    $captureProcess = Find-ExactProcess $run.consoleCaptureProcessId $run.consoleCaptureStartTimeUtcTicks $app
    Require ($null -ne $gameProcess -and $null -ne $captureProcess) 'The game or helper identity could not be verified.'
    $evidence.operationId = "$operation"
    $evidence.game = @{ id = $gameProcess.Id; startTimeUtcTicks = "$($run.startTimeUtcTicks)" }
    $evidence.capture = @{ id = $captureProcess.Id; startTimeUtcTicks = "$($run.consoleCaptureStartTimeUtcTicks)" }
    $steps.Add('Bound template started the exact game and helper')

    $stage = 'initial-command-and-logs'
    $expected = @{}
    $expected["synthetic startup $mode"] = $expectedStream
    if ($LogSource -eq 'Console') { $expected['synthetic stderr startup'] = 'Stderr' }
    Wait-ForLogs $operation $expected | Out-Null
    $sent = Invoke-HostApi "$profileRoute/console" Post @{ operationId = $operation; command = 'fixture first' }
    Require ($sent.ok -and $sent.code -eq 'ConsoleCommandSent') "Initial console dispatch failed ($($sent.code))."
    $expected['synthetic echo first'] = $expectedStream
    $before = Wait-ForLogs $operation $expected
    Require (![string]::IsNullOrEmpty($before.cursor)) 'The first Host did not issue an exact-run log cursor.'
    $steps.Add('Initial configured output and stdin roundtrip passed')

    $stage = 'interrupt-host-and-reattach'
    # Normal Quit blocks while managed runs exist. Interrupt only the held
    # handle for this disposable Host and leave its children running.
    Stop-OwnedProcess $first $app
    Require ($first.HasExited -and !$gameProcess.HasExited -and !$captureProcess.HasExited) 'Interrupting the Host ended a managed child.'
    $second = Start-OwnedHost 'second'
    Wait-ForHost $second
    Require ($second.Id -ne $first.Id) 'The restarted Host did not have a distinct process ID.'
    $evidence.secondHostPid = $second.Id
    $snapshot = Invoke-HostApi '/api/local/snapshot'
    $reattached = @($snapshot.runs | Where-Object { $_.profileId -eq "$profileId" })
    $current = Read-RecordedRun
    $matched = $snapshot.mode -eq 'Host' -and $snapshot.startupRecovery.previousSessionInterrupted -and $reattached.Count -eq 1 -and
        $reattached[0].runOperationId -eq "$operation" -and $reattached[0].processId -eq $gameProcess.Id -and
        $null -eq $reattached[0].onlinePlayers -and !$reattached[0].playerCountTrusted -and $null -eq $reattached[0].autoShutdownAtUtc
    Require $matched 'The new Host did not report interruption and reattach the exact game with Unknown occupancy.'
    $sameChildren = $current.operationId -eq "$operation" -and !$gameProcess.HasExited -and !$captureProcess.HasExited -and
        $current.processId -eq $run.processId -and $current.startTimeUtcTicks -eq $run.startTimeUtcTicks -and
        $current.executablePath -ieq $fixture -and $current.consoleCaptureProcessId -eq $run.consoleCaptureProcessId -and
        $current.consoleCaptureStartTimeUtcTicks -eq $run.consoleCaptureStartTimeUtcTicks -and $current.consoleCaptureExecutablePath -ieq $app
    Require $sameChildren 'The restarted Host changed the game or capture helper identity.'
    $steps.Add('Distinct packaged Host process reattached the same operation, game and helper')

    $stage = 'post-restart-command-and-logs'
    $wrong = Invoke-HostApi "$profileRoute/console" Post @{ operationId = [guid]::NewGuid(); command = 'fixture stale' }
    Require (!$wrong.ok -and $wrong.code -eq 'ManagedRunChanged') "Wrong operation ID was not denied ($($wrong.code))."
    $cursor = [Uri]::EscapeDataString($before.cursor)
    $staleLogs = Invoke-HostApi "$profileRoute/logs?limit=24&cursor=$cursor"
    Require (!$staleLogs.ok -and $staleLogs.code -eq 'InvalidLogCursor') 'The previous Host log cursor remained valid.'
    $later = Invoke-HostApi "$profileRoute/console" Post @{ operationId = $operation; command = 'fixture later' }
    Require ($later.ok -and $later.code -eq 'ConsoleCommandSent') "Post-restart console dispatch failed ($($later.code))."
    $expected['synthetic echo later'] = $expectedStream
    $after = Wait-ForLogs $operation $expected
    $excluded = @('synthetic unexpected stale command')
    if ($LogSource -eq 'File') {
        $excluded += @('synthetic pre-run file bytes', 'synthetic save folder decoy', 'synthetic stderr startup')
    }
    Require (!($after.records | Where-Object { $_.message -in $excluded })) 'Output included a wrong-run command or an unselected source.'
    $steps.Add('Wrong operation and prior cursor denied, with retained and new output after restart')

    $stage = 'graceful-exact-stop'
    $stopMarker = Join-Path $working "$mode.stopped"
    Require (!(Test-Path -LiteralPath $stopMarker)) 'The fixture wrote a Stop marker before the Host Stop request.'
    $stopped = Invoke-HostApi "$profileRoute/stop" Post -Timeout 20
    Require ($stopped.ok -and $stopped.code -eq 'CustomExecutableStopped') "Graceful Stop failed ($($stopped.code)): $($stopped.message)"
    $exited = $gameProcess.WaitForExit(8000) -and $gameProcess.ExitCode -eq 0 -and $captureProcess.WaitForExit(8000)
    Require $exited 'The exact game or capture helper did not finish after graceful Stop.'
    $received = (Test-Path -LiteralPath $stopMarker -PathType Leaf) -and [IO.File]::ReadAllText($stopMarker) -ceq $nonce -and
        !(Test-Path -LiteralPath (Join-Path $save "$mode.stopped")) -and $null -eq (Read-RecordedRun)
    Require $received 'The synthetic Stop receipt or run record did not match the verified fixture.'
    $archivePath = Join-Path $stateRoot 'run-archive.json'
    Require ((Get-Item -LiteralPath $archivePath).Length -le 128KB) 'The disposable archive exceeds its evidence bound.'
    $archive = @(Get-Content -LiteralPath $archivePath -Raw | ConvertFrom-Json |
        Where-Object { $_.operationId -eq "$operation" -and $_.profileId -eq "$profileId" })
    Require ($archive.Count -eq 1 -and $archive[0].reason -eq 'GracefulStop') 'The exact stopped operation was not archived as a graceful Stop.'
    $steps.Add('Graceful Stop exited the exact children, wrote the synthetic receipt and archived the operation')

    $stage = 'quit-second-host'
    $quit = Invoke-HostApi '/api/local/quit' Post
    Require ($quit.ok -and $second.WaitForExit(8000) -and $second.ExitCode -eq 0) 'The stopped disposable Host did not close normally.'
    $evidence.result = 'Passed'
}
catch {
    $failure = $_.Exception.Message.Replace($caseRoot, '<disposable-root>')
    $evidence.failedStage = $stage
    $evidence.failure = $failure.Substring(0, [Math]::Min(1000, $failure.Length))
}
finally {
    foreach ($process in $ownedApps) {
        try { Stop-OwnedProcess $process $app }
        catch { $cleanupFailures.Add('The exact disposable Host could not be cleaned up.') }
        finally { $process.Dispose() }
    }
    if ($null -eq $run) {
        try { $run = Read-RecordedRun }
        catch { $cleanupFailures.Add('The disposable run record could not be read for cleanup.') }
    }
    $children = @(
        @{ process = $gameProcess; id = $run.processId; ticks = $run.startTimeUtcTicks; path = $fixture }
        @{ process = $captureProcess; id = $run.consoleCaptureProcessId; ticks = $run.consoleCaptureStartTimeUtcTicks; path = $app }
    )
    foreach ($child in $children) {
        try {
            if ($null -eq $child.process -and $child.id) {
                $child.process = Find-ExactProcess $child.id $child.ticks $child.path
            }
            Stop-OwnedProcess $child.process $child.path
        }
        catch { $cleanupFailures.Add('A recorded disposable child could not be verified or cleaned up.') }
        finally { if ($null -ne $child.process) { $child.process.Dispose() } }
    }
    if ($cleanupFailures.Count) {
        $evidence.result = 'Failed'
        $evidence.cleanupFailures = $cleanupFailures
    }
    if ($failure) {
        try { $evidence.hostStderr = @{ first = Read-DiagnosticTail 'first'; second = Read-DiagnosticTail 'second' } }
        catch { Write-Warning 'A disposable Host diagnostic tail was unavailable.' }
    }
    if (!$EvidenceDirectory) { $EvidenceDirectory = Join-Path $caseRoot 'evidence' }
    [IO.Directory]::CreateDirectory($EvidenceDirectory) | Out-Null
    $evidencePath = Join-Path $EvidenceDirectory "packaged-host-restart-$mode-$caseId.json"
    [IO.File]::WriteAllText($evidencePath, ($evidence | ConvertTo-Json -Depth 8))
    Write-Host "Packaged Host restart evidence: $evidencePath"
}
if ($null -ne $failure -or $cleanupFailures.Count) { throw "Packaged Custom Host smoke failed during $stage. $($evidence.failure)" }
Write-Host "PASS packaged Windows Host restart with $LogSource logs, exact game/helper reattachment, command roundtrip and graceful Stop"
