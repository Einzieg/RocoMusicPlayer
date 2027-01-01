param(
    [string]$DDPackagePath,
    [ValidatePattern('^(0|[1-9]\d{0,4})\.(0|[1-9]\d{0,4})\.(0|[1-9]\d{0,4})$')]
    [string]$Version = '1.1.0',
    [string]$DD72000PackagePath
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($PSVersionTable.PSVersion.Major -lt 7) { throw '请使用 PowerShell 7。' }
$projectRoot = Split-Path -Parent $PSScriptRoot
$sdk = & (Join-Path $PSScriptRoot 'packaging/Find-DotnetSdk.ps1')
$compiler = (Get-Command makensis -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
if (!$compiler) {
    $compiler = @(
        (Join-Path ${env:ProgramFiles(x86)} 'NSIS/makensis.exe')
        if ($env:NSIS_HOME) { Join-Path $env:NSIS_HOME 'makensis.exe' }
        (Join-Path $env:LOCALAPPDATA 'tauri/NSIS/makensis.exe')
    ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}
if (!$compiler) { throw '需要 NSIS 3，请安装后将 makensis.exe 加入 PATH。' }
$sevenZip = (Get-Command 7z -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
if (!$sevenZip) { $sevenZip = Join-Path $env:ProgramFiles '7-Zip/7z.exe' }
if (!(Test-Path -LiteralPath $sevenZip -PathType Leaf)) { throw '需要 7-Zip 来提取驱动和校验安装包。' }

$output = New-Item -ItemType Directory -Force -Path (Join-Path $projectRoot 'artifacts')
$buildRoot = [IO.Path]::GetFullPath((Join-Path $output.FullName 'intermediate'))
$stage = New-Item -ItemType Directory -Force -Path (Join-Path $buildRoot ('wpf-' + [guid]::NewGuid().ToString('N')))
$payload = Join-Path $stage.FullName 'app'
$probe = Join-Path $stage.FullName 'check'
$name = 'RocoMusicPlayer-win-x64-Setup.exe'
$installer = Join-Path $stage.FullName $name
$expected = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'packaging/dd-package-hashes.json') -Raw -Encoding UTF8 | ConvertFrom-Json -AsHashtable

function Expand-DDPackage([string]$fileName, [string]$revision, [string]$hash, [string[]]$files) {
    $archive = Join-Path $stage.FullName $fileName
    $url = "https://raw.githubusercontent.com/ddxoft/master/$revision/$fileName"
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try {
            Invoke-WebRequest -Uri $url -OutFile $archive -MaximumRetryCount 2
            break
        } catch [IO.IOException], [Net.Http.HttpRequestException] {
            if ($attempt -eq 3) { throw }
            Write-Warning "获取 $fileName 时连接中断，正在重试。"
        }
    }
    if ((Get-FileHash -LiteralPath $archive).Hash -ne $hash) { throw "DD 厂商压缩包校验失败 $fileName" }
    & $sevenZip x -y -bso0 -bsp0 "-o$($stage.FullName)" $archive @files
}

try {
    if ($DDPackagePath) {
        $ddRoot = (Resolve-Path -LiteralPath $DDPackagePath).Path
    } else {
        $files = @($expected.Keys | Where-Object { $_ -eq 'ddhid.63340.dll' -or $_.StartsWith('drv/') } | ForEach-Object { "2.hid/$_" })
        Expand-DDPackage '2026.DD.EV.HVCI.63xxx.7z' '34a1608ac3754674eb4d2487dc8859b1523bd290' `
            'C8FD7B9C88111851BF741DF0EA700F24A7227F21DD1C3DAFE4DE80786EEC5C4A' $files
        $ddRoot = Join-Path $stage.FullName '2.hid'
    }
    if ($DD72000PackagePath) {
        $updatedRoot = (Resolve-Path -LiteralPath $DD72000PackagePath).Path
    } else {
        $files = @('hid.72000.dll') + @($expected.Keys | Where-Object { $_.StartsWith('drv72000/') } | ForEach-Object { $_.Replace('drv72000/', 'hid.drv/') })
        Expand-DDPackage 'hid.7xxxx.7z' 'ffe315a60e9fe4f4c63ceaec790b747d189adc47' `
            '728632DECC9339D780C708A92F6185E86E04DE5E59538AA1ACA9AC68563B1B1F' $files
        $updatedRoot = $stage.FullName
    }

    $ddTarget = Join-Path $payload 'drivers/dd'
    foreach ($folder in 'drv','drv72000') {
        $driver = New-Item -ItemType Directory -Force -Path (Join-Path $ddTarget $folder)
        & (Join-Path $PSScriptRoot 'packaging/Stage-DDRuntime.ps1') -RuntimeDirectory ([Environment]::SystemDirectory) -DriverDirectory $driver.FullName
    }
    foreach ($entry in $expected.GetEnumerator()) {
        $from = if ($entry.Key -eq 'hid.72000.dll' -or $entry.Key.StartsWith('drv72000/')) {
            Join-Path $updatedRoot $entry.Key.Replace('drv72000/', 'hid.drv/')
        } else {
            Join-Path $ddRoot $entry.Key
        }
        if ((Get-FileHash -LiteralPath $from).Hash -ne $entry.Value) { throw "DD 组件校验失败 $from" }
        if ([IO.Path]::GetExtension($from) -in '.dll','.exe','.cat','.sys') {
            if ((Get-AuthenticodeSignature -LiteralPath $from).Status -ne 'Valid') { throw "DD 组件签名无效 $from" }
        }
        Copy-Item -LiteralPath $from -Destination (Join-Path $ddTarget $entry.Key)
    }

    & $sdk publish (Join-Path $projectRoot 'src/RocoPlayer/RocoPlayer.csproj') -c Release -r win-x64 --self-contained true "-p:Version=$Version" -o $payload
    # hid.72000.dll also imports this runtime when it is loaded by the player.
    Copy-Item -LiteralPath (Join-Path $ddTarget 'drv72000/vcruntime140.dll') -Destination $payload -Force
    & $sdk publish (Join-Path $projectRoot 'tools/RocoPlayer.DDSetup/RocoPlayer.DDSetup.csproj') -c Release -r win-x64 --self-contained true "-p:Version=$Version" -o $probe
    # The installed helper shares the player's .NET runtime. Preflight can run before either is installed.
    foreach ($extension in 'exe','dll','deps.json','runtimeconfig.json') {
        Copy-Item -LiteralPath (Join-Path $probe "RocoPlayer.DDSetup.$extension") -Destination $payload
    }

    $removeList = Join-Path $stage.FullName 'uninstall-files.nsh'
    function Get-UninstallEntries([IO.DirectoryInfo]$folder, [string]$target) {
        foreach ($file in $folder.EnumerateFiles()) {
            'Delete "' + $target + '\' + $file.Name.Replace('$','$$') + '"'
        }
        foreach ($child in $folder.EnumerateDirectories()) {
            $childTarget = $target + '\' + $child.Name.Replace('$','$$')
            '!insertmacro IfPackageDirectory "' + $childTarget + '"'
            Get-UninstallEntries $child $childTarget
            'RMDir "' + $childTarget + '"'
            '${EndIf}'
        }
    }
    Get-UninstallEntries (Get-Item -LiteralPath $payload) '$INSTDIR' | Set-Content -LiteralPath $removeList -Encoding UTF8
    $icon = Join-Path $projectRoot 'src/RocoPlayer/Assets/icon.ico'
    $defines = @("/DSTAGE=$payload","/DCHECK=$probe","/DOUTFILE=$installer","/DICON=$icon","/DREMOVE_LIST=$removeList","/DVERSION=$Version")
    & $compiler /INPUTCHARSET UTF8 /V2 @defines (Join-Path $PSScriptRoot 'packaging/RocoPlayer.nsi')

    & $sevenZip t -bso0 -bsp0 $installer
    $verify = Join-Path $stage.FullName 'verify'
    $files = @('RocoPlayer.exe','RocoPlayer.dll','vcruntime140.dll','RocoPlayer.DDSetup.exe','RocoPlayer.DDSetup.dll','RocoPlayer.DDSetup.runtimeconfig.json')
    $files += @($expected.Keys | ForEach-Object { "drivers/dd/$_" })
    foreach ($folder in 'drv','drv72000') {
        $files += @(Get-ChildItem -LiteralPath (Join-Path $ddTarget $folder) -Filter '*.dll' -File | ForEach-Object { "drivers/dd/$folder/$($_.Name)" })
    }
    & $sevenZip x -y -bso0 -bsp0 "-o$verify" $installer @files '$PLUGINSDIR/dd-check/*'
    foreach ($file in $files) {
        if ((Get-FileHash -LiteralPath (Join-Path $verify $file)).Hash -ne (Get-FileHash -LiteralPath (Join-Path $payload $file)).Hash) {
            throw "安装包内容与构建结果不同 $file"
        }
    }
    # Exercise the exact preflight payload NSIS will extract, without installing a driver on the builder.
    $probeExe = Join-Path $verify '$PLUGINSDIR/dd-check/RocoPlayer.DDSetup.exe'
    $process = Start-Process -FilePath $probeExe -WorkingDirectory $verify -ArgumentList '--check-install','--driver-dir','.','--log-dir','logs' -WindowStyle Hidden -Wait -PassThru
    $events = Get-ChildItem -LiteralPath (Join-Path $verify 'logs') -Filter '*.jsonl' -File | Get-Content -Encoding UTF8 | ConvertFrom-Json
    $result = @($events | Where-Object event -eq 'result')
    if ($process.ExitCode -notin 0,2,3 -or $result.Count -ne 1 -or $result[0].code -ne $process.ExitCode -or 'vendor_started' -in $events.event) {
        throw '安装包内的 DD 预检查助手未正常返回'
    }
    Write-Output "DD preflight: $($result[0].reason) ($($process.ExitCode))"
    $digest = (Get-FileHash -LiteralPath $installer).Hash.ToLowerInvariant()
    Move-Item -LiteralPath $installer -Destination (Join-Path $output.FullName $name) -Force
    Set-Content -LiteralPath (Join-Path $output.FullName 'SHA256SUMS.txt') -Value "$digest  $name" -Encoding UTF8
    Write-Output (Join-Path $output.FullName $name)
} finally {
    $completed = Get-Item -LiteralPath $stage.FullName
    if ($completed.Parent.FullName -eq $buildRoot -and $completed.Name -match '^wpf-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $completed.FullName -Recurse -Force
    }
}
