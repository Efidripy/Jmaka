param(
  [string]$Configuration = "Release",
  [ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9._-]*$')]
  [string]$Rid = "linux-x64"
)

$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$Project = Join-Path $RepoRoot "src\Jmaka.Api\Jmaka.Api.csproj"
$Artifacts = Join-Path $RepoRoot "artifacts"
$Archive = "jmaka-$Rid.tar.gz"
$Stage = Join-Path $Artifacts ([Guid]::NewGuid().ToString("N"))
$OutDir = Join-Path $Stage "publish"
$TarPath = Join-Path $Stage $Archive

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
try {
  & dotnet publish $Project -c $Configuration -r $Rid --self-contained false -o $OutDir
  if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
  $required = @("Jmaka.Api.dll", "LibHeifSharp.dll", "licenses/heif/NOTICE.txt",
      "licenses/heif/LGPL-3.0.txt", "licenses/heif/GPL-3.0.txt")
  if ($Rid -in @("linux-x64", "linux-arm64")) { $required += "libheif.so" }
  foreach ($file in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $OutDir $file) -PathType Leaf)) {
      throw "$file is missing from publish output."
    }
  }
  foreach ($runtime in @("data", "upload", "upload-original", "preview", "resized", "split", "split3",
      "oknofix", "oknoscale", "edits", "edits-preview", "video", "video-out", "video-overlays")) {
    if (Test-Path -LiteralPath (Join-Path $OutDir $runtime)) {
      throw "Publish output contains runtime directory: $runtime"
    }
  }

  & tar -C $OutDir -czf $TarPath .
  if ($LASTEXITCODE -ne 0) { throw "tar failed ($LASTEXITCODE)" }
  $hash = (Get-FileHash -LiteralPath $TarPath -Algorithm SHA256).Hash.ToLowerInvariant()
  "$hash  $Archive" | Set-Content -LiteralPath "$TarPath.sha256" -Encoding ASCII

  Move-Item -LiteralPath $TarPath, "$TarPath.sha256" -Destination $Artifacts -Force
  Write-Host "Created: $Artifacts/$Archive and $Archive.sha256"
} finally {
  if ((Split-Path -Parent (Resolve-Path -LiteralPath $Stage).Path) -eq (Resolve-Path -LiteralPath $Artifacts).Path) {
    Remove-Item -LiteralPath $Stage -Recurse -Force
  }
}
