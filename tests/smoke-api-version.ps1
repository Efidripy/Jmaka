param(
    [int]$StartupTimeoutSec = 45
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path $PSScriptRoot -Parent
$projectDir = Join-Path $repoRoot "src/Jmaka.Api"
$appDll = Join-Path $projectDir "bin/Release/net10.0/Jmaka.Api.dll"
$smokeRoot = Join-Path ([System.IO.Path]::GetTempPath()) ("jmaka-smoke-" + [Guid]::NewGuid().ToString("N"))
$stdoutPath = Join-Path $smokeRoot "app.stdout.log"
$stderrPath = Join-Path $smokeRoot "app.stderr.log"

New-Item -ItemType Directory -Path $smokeRoot -Force | Out-Null

$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = ([System.Net.IPEndPoint]$listener.LocalEndpoint).Port
$listener.Stop()

$psi = [System.Diagnostics.ProcessStartInfo]::new()
$psi.FileName = "dotnet"
# Run the built dll directly: `dotnet run` leaves a child app alive that holds the redirected pipes open (hangs on Linux).
$psi.WorkingDirectory = $projectDir
$psi.Arguments = "`"$appDll`" --urls http://127.0.0.1:$port"
$psi.UseShellExecute = $false
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.EnvironmentVariables["ASPNETCORE_ENVIRONMENT"] = "Development"
$psi.EnvironmentVariables["JMAKA_STORAGE_ROOT"] = $smokeRoot
$psi.EnvironmentVariables["JMAKA_BASE_PATH"] = "/"

$process = [System.Diagnostics.Process]::new()
$process.StartInfo = $psi

try {
    [void]$process.Start()
    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()

    $baseUri = "http://127.0.0.1:$port"
    $versionUri = "$baseUri/api/version"
    $deadline = (Get-Date).AddSeconds($StartupTimeoutSec)
    $response = $null

    while ((Get-Date) -lt $deadline) {
        if ($process.HasExited) {
            throw "Jmaka exited before smoke endpoint became available."
        }

        try {
            $response = Invoke-RestMethod -Uri $versionUri -TimeoutSec 3
            break
        } catch {
            Start-Sleep -Milliseconds 500
        }
    }

    if ($null -eq $response) {
        throw "Timed out waiting for $versionUri"
    }

    $project = [xml](Get-Content -Raw -LiteralPath (Join-Path $projectDir "Jmaka.Api.csproj"))
    $expectedVersion = $project.Project.PropertyGroup.Version
    if ([string]::IsNullOrWhiteSpace($expectedVersion) -or $response.version -cne $expectedVersion) {
        throw "Expected /api/version to report '$expectedVersion', got '$($response.version)'."
    }

    Write-Host "Smoke PASS: /api/version -> $($response.version)"
} finally {
    if (-not $process.HasExited) {
        try {
            $childIds = @(Get-CimInstance Win32_Process | Where-Object { $_.ParentProcessId -eq $process.Id } | Select-Object -ExpandProperty ProcessId)
            if ($childIds.Count -gt 0) {
                Stop-Process -Id $childIds -Force -ErrorAction SilentlyContinue
            }
        } catch {
        }

        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        $null = $process.WaitForExit(5000)
    }

    $stdout = $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult()

    $stdout | Set-Content -Path $stdoutPath -Encoding UTF8
    $stderr | Set-Content -Path $stderrPath -Encoding UTF8
}
