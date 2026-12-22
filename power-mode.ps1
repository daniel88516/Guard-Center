# Guard Center Power Guard CLI. ASCII source for Windows PowerShell 5.1 compatibility.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File .\power-mode.ps1 status
# Actions: status, set server|balanced|performance, default <mode>, restore
param(
    [Parameter(Position = 0)]
    [ValidateSet('status', 'set', 'default', 'restore')]
    [string]$Action = 'status',
    [Parameter(Position = 1)]
    [string]$Value = ''
)
$ErrorActionPreference = 'Stop'
try {
    $valid = @('server', 'balanced', 'performance')
    if (($Action -eq 'set' -or $Action -eq 'default') -and $Value -notin $valid) {
        throw 'Mode must be server, balanced, or performance.'
    }
    $pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', 'GuardCenter.PowerModes',
        [System.IO.Pipes.PipeDirection]::InOut)
    try {
        $pipe.Connect(2500)
        $request = @{ Action = $Action; Mode = $Value } |
            ConvertTo-Json -Compress
        $writer = [System.IO.StreamWriter]::new($pipe, [System.Text.UTF8Encoding]::new($false), 1024, $true)
        $reader = [System.IO.StreamReader]::new($pipe, [System.Text.Encoding]::UTF8, $false, 1024, $true)
        try {
            $writer.AutoFlush = $true
            $writer.WriteLine($request)
            $readTask = $reader.ReadLineAsync()
            if (-not $readTask.Wait(12000)) { throw 'Guard Center IPC response timeout.' }
            $line = $readTask.Result
            if (-not $line) { throw 'Guard Center did not respond.' }
            $result = $line | ConvertFrom-Json
            Write-Output $line
            if (-not $result.Success) { exit 2 }
        }
        finally {
            $reader.Dispose()
            $writer.Dispose()
        }
    }
    finally {
        $pipe.Dispose()
    }
}
catch {
    [Console]::Error.WriteLine('Power Guard: ' + $_.Exception.Message)
    exit 2
}
