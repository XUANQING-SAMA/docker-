# 需要 Windows PowerShell 5.1 或 PowerShell 7，使用系统自带的 .NET Framework 4.x 编译器
$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path -LiteralPath $csc)) {
    throw '未找到 .NET Framework 的 csc.exe，无法编译。'
}

$exe = Join-Path $root '启动Dify.exe'

& $csc /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 `
    "/win32icon:$root\Dify.ico" `
    "/win32manifest:$root\app.manifest" `
    "/resource:$root\Dify.ico,DifyLauncher.Dify.ico" `
    "/out:$exe" `
    "$root\DifyLauncher.cs"

if ($LASTEXITCODE -ne 0) { throw "编译失败，csc 退出码：$LASTEXITCODE" }

Get-Item -LiteralPath $exe | Select-Object FullName, Length, LastWriteTime
