param(
    [Parameter(Mandatory=$true)]
    [string]$InputMocap,
    [Parameter(Mandatory=$true)]
    [string]$SkeletonJson,
    [string]$OutDir = ".\out_mocap",
    [string]$ActionName = "Custom_Emote",
    [string]$Prefix = "emote_mocap",
    [double]$Duration = 19.0,
    [double]$TrimStart = 0.0,
    [double]$TrimEnd = -1.0,
    [ValidateSet("fit", "realtime")]
    [string]$TimeMode = "fit",
    [double]$MaxRadius = 0.75,
    [int]$LoopBlend = 15,
    [int]$SmoothPasses = 1,
    [string]$BlenderExe = "blender",
    [switch]$RenderPreview,
    [switch]$NoFootLock,
    [switch]$NoLoop
)

$ErrorActionPreference = "Stop"
$ScriptPath = Join-Path $PSScriptRoot "retarget_mocap_to_pb.py"

if (-not (Test-Path -LiteralPath $InputMocap)) {
    throw "Input mocap file not found: $InputMocap"
}
if (-not (Test-Path -LiteralPath $SkeletonJson)) {
    throw "Skeleton JSON not found: $SkeletonJson (export via PBEmoteStudio BlenderBridge)"
}

$argsList = @(
    "--background", "--factory-startup",
    "--python", $ScriptPath, "--",
    "--input", $InputMocap,
    "--skeleton-json", $SkeletonJson,
    "--out-dir", $OutDir,
    "--action-name", $ActionName,
    "--prefix", $Prefix,
    "--duration", "$Duration",
    "--trim-start", "$TrimStart",
    "--trim-end", "$TrimEnd",
    "--time-mode", $TimeMode,
    "--max-radius", "$MaxRadius",
    "--loop-blend", "$LoopBlend",
    "--smooth-passes", "$SmoothPasses"
)
if ($RenderPreview) { $argsList += "--render-preview" }
if ($NoFootLock)    { $argsList += "--no-foot-lock" }
if ($NoLoop)        { $argsList += "--no-loop" }

Write-Host "[PBEmote-CustomTools] Running Blender mocap retargeter..." -ForegroundColor Cyan
& $BlenderExe @argsList
if ($LASTEXITCODE -ne 0) {
    throw "Blender retargeter exited with code $LASTEXITCODE"
}
Write-Host "[PBEmote-CustomTools] Done! Outputs saved in: $OutDir" -ForegroundColor Green
