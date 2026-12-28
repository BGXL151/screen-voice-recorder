# 用系统自带的 C# 编译器编译（不需要 Visual Studio / .NET SDK）
# 注意：源码是 UTF-8（无 BOM），csc 必须加 /codepage:65001，否则界面与输出里的中文会乱码。
$src = Join-Path $PSScriptRoot "Recorder.cs"
$out = Join-Path $PSScriptRoot "ScreenVoiceRecorder.exe"

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { $csc = "C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe" }
if (-not (Test-Path $csc)) { Write-Error "找不到 csc.exe，请确认系统已安装 .NET Framework 4.x"; exit 1 }

if (Test-Path $out) { Remove-Item $out -Force }
& $csc /nologo /target:winexe /codepage:65001 /optimize "/out:$out" $src /r:System.Windows.Forms.dll /r:System.Drawing.dll
if (Test-Path $out) {
    Write-Host ("BUILD OK  " + $out + "  (" + (Get-Item $out).Length + " bytes)")
} else {
    Write-Error "编译失败"
    exit 1
}
