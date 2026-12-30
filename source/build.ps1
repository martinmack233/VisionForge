param([string]$DotNet = 'dotnet', [switch]$Publish, [switch]$SkipTests)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
$previousDotnetRoot = $env:DOTNET_ROOT
$previousPath = $env:PATH
try {
    $resolvedDotnet = (Get-Command $DotNet -ErrorAction Stop).Source
    $env:DOTNET_ROOT = Split-Path $resolvedDotnet -Parent
    $env:PATH = $env:DOTNET_ROOT + ';' + $env:PATH
    $sdk = & $DotNet --version
    if ($LASTEXITCODE -ne 0 -or $sdk -notlike '10.*') { throw '需要 global.json 指定的 .NET 10 SDK；可通过 -DotNet 指定已有 dotnet.exe。' }
    & $DotNet restore VisionPlatform.sln --locked-mode; if ($LASTEXITCODE -ne 0) { throw '开发依赖的锁定还原失败。' }
    & (Join-Path $PSScriptRoot 'tools/write-build-identity.ps1') -ProjectRoot $PSScriptRoot
    & $DotNet build VisionPlatform.sln -c Release --no-restore; if ($LASTEXITCODE -ne 0) { throw '构建失败。' }
    if (-not $SkipTests) { & $DotNet test VisionPlatform.sln -c Release --no-build --no-restore; if ($LASTEXITCODE -ne 0) { throw '回归失败，未发布。' } }
    if ($Publish) {
        [xml]$version = Get-Content -LiteralPath build/Version.props
        $name = 'VisionForge-' + $version.Project.PropertyGroup.VisionProductVersion + '-win-x64'
        $destination = Join-Path $PSScriptRoot ('artifacts/' + $name)
        if (Test-Path -LiteralPath $destination) { throw "发布目录已存在，拒绝覆盖：$destination" }
        # Keep the station executable and its private dependencies separate from WPF.
        $panelOutput = Join-Path $PSScriptRoot "artifacts/$name-workers/VisionForge.AlgorithmWorker"
        if (Test-Path -LiteralPath $panelOutput) { throw "Worker 发布目录已存在，请选择干净的输出目录。$panelOutput" }
        $panelProject = "src/VisionForge.AlgorithmWorker/AlgorithmWorker.csproj"
        & $DotNet restore $panelProject --locked-mode -r win-x64 -p:SelfContained=true
        if ($LASTEXITCODE -ne 0) { throw "AlgorithmWorker 还原失败。" }
        & $DotNet publish $panelProject -c Release -r win-x64 --self-contained true --no-restore -o $panelOutput
        if ($LASTEXITCODE -ne 0) { throw "AlgorithmWorker 发布失败。" }
        Copy-Item -LiteralPath build/source-manifest.json -Destination $panelOutput
        Write-Output "AlgorithmWorker: $panelOutput"
        # Publish desktop last so the WPF WindowsBase implementation wins over the console facade.
        foreach ($project in @('VisionPlatform.Console','VisionPlatform.RuntimeHost','VisionPlatform.BoqWorker','VisionForge.StationTest','VisionPlatform.Editor.Wpf')) {
            $projectFile = "src/$project/$project.csproj"
            & $DotNet restore $projectFile --locked-mode -r win-x64 -p:SelfContained=true
            if ($LASTEXITCODE -ne 0) { throw "win-x64 发布依赖的锁定还原失败：$project" }
            & $DotNet publish $projectFile -c Release -r win-x64 --self-contained true --no-restore -o $destination
            if ($LASTEXITCODE -ne 0) { throw "发布失败：$project" }
        }
        Copy-Item -LiteralPath build/source-manifest.json -Destination (Join-Path $destination 'source-manifest.json')
        Write-Output "Publish binaries: $destination; use tools/package-visionforge.py to stage resources and create the verified ZIP."
    }
}
finally { $env:DOTNET_ROOT = $previousDotnetRoot; $env:PATH = $previousPath; Pop-Location }
