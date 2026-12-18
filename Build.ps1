<#
  Build.ps1 — ClaudeUsageClock.exe 빌드
  Windows 기본 .NET Framework 4 csc.exe 만 쓴다(별도 설치 없음).
#>
$ErrorActionPreference = 'Stop'
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
$out = Join-Path $dir 'ClaudeUsageClock.exe'
$wpf = Join-Path (Split-Path -Parent $csc) 'WPF'   # UI Automation
& $csc /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 "/out:$out" `
    /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll `
    "/reference:$wpf\UIAutomationClient.dll" "/reference:$wpf\UIAutomationTypes.dll" "/reference:$wpf\WindowsBase.dll" `
    (Join-Path $dir 'src\ClaudeUsageClock.cs')
if ($LASTEXITCODE -ne 0) { throw "csc 실패 (exit $LASTEXITCODE)" }
Write-Host "[빌드 완료] $out"
