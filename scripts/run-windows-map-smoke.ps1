# Run the Windows reference app against its real packaged map host and WebView2 runtime.
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$app = Join-Path $repo 'apps/Honua.Mobile.App'
$tfm = 'net11.0-windows10.0.19041.0'
$runDir = Join-Path ([IO.Path]::GetTempPath()) ('honua-map-smoke-' + [guid]::NewGuid())
New-Item -ItemType Directory -Path $runDir | Out-Null
$previousResult = $env:HONUA_MAP_SMOKE_RESULT
$previousProfile = $env:WEBVIEW2_USER_DATA_FOLDER
$previousFlags = $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS
$appProcess = $null
try {
    $project = Join-Path $app 'Honua.Mobile.App.csproj'
    dotnet build $project -c Release -f $tfm -r win-x64 --no-restore -p:Platform=x64 -p:HonuaMapSmoke=true
    if ($LASTEXITCODE -ne 0) { throw "Reference app smoke build failed ($LASTEXITCODE)" }

    $executables = @(Get-ChildItem (Join-Path $app 'bin') -Recurse -Filter 'Honua.Mobile.App.exe' |
        Where-Object { $_.DirectoryName -like "*Release*$tfm*win-x64" })
    if ($executables.Count -ne 1) { throw "Expected one Windows app executable, found $($executables.Count)" }
    $exe = $executables[0]
    $env:HONUA_MAP_SMOKE_RESULT = Join-Path $runDir 'result.txt'
    $env:WEBVIEW2_USER_DATA_FOLDER = Join-Path $runDir 'webview'
    $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = "$previousFlags --use-angle=swiftshader --enable-unsafe-swiftshader".Trim()
    $appProcess = Start-Process -FilePath $exe.FullName -WorkingDirectory $exe.DirectoryName -PassThru
    $deadline = [datetime]::UtcNow.AddSeconds(165)
    while (!(Test-Path $env:HONUA_MAP_SMOKE_RESULT)) {
        if ($appProcess.HasExited) { throw "Reference app exited before reporting a result ($($appProcess.ExitCode))" }
        if ([datetime]::UtcNow -gt $deadline) { throw 'Reference app timed out before reporting a result' }
        Start-Sleep -Milliseconds 500
    }
    $result = Get-Content -Raw $env:HONUA_MAP_SMOKE_RESULT
    if ($result -ne 'PASS') { throw $result }
    Write-Host 'PASS Windows WebView2 map smoke'
} finally {
    if ($appProcess -and !$appProcess.HasExited) { Stop-Process -InputObject $appProcess -Force; $appProcess.WaitForExit() }
    $env:HONUA_MAP_SMOKE_RESULT = $previousResult
    $env:WEBVIEW2_USER_DATA_FOLDER = $previousProfile
    $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = $previousFlags
    Remove-Item -Recurse -Force $runDir -ErrorAction SilentlyContinue
}
