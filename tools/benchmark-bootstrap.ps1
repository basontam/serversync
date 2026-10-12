param(
    [string]$HostName = 'managed-example',
    [string]$RemoteFile = '/srv/example/claude/sample-build/release/ttmux-win32-x64/resources/app.asar',
    [int]$SampleMiB = 64
)

$ErrorActionPreference = 'Stop'
$quotedFile = "'" + $RemoteFile.Replace("'", "'\''") + "'"
$sampleBytes = [long]$SampleMiB * 1MB
$readCommand = "head -c $sampleBytes $quotedFile"
foreach ($case in @(
    @{ Name = '原始字节'; Command = $readCommand },
    @{ Name = '默认 gzip'; Command = "$readCommand | gzip -c" },
    @{ Name = '快速 gzip'; Command = "$readCommand | gzip -1c" },
    @{ Name = '并行 gzip'; Command = "$readCommand | pigz -p 2 -c" }
)) {
    # 只读取样本并丢弃下载流，不修改远端和本地项目。
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = (Get-Command ssh.exe).Source
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.Arguments = "-T -o BatchMode=yes -o Compression=no -o ConnectTimeout=10 $HostName `"$($case.Command)`""
    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $info
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try {
        $process.Start() | Out-Null
        $errorTask = $process.StandardError.ReadToEndAsync()
        $buffer = New-Object byte[] 262144
        $received = 0L
        while (($count = $process.StandardOutput.BaseStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
            $received += $count
        }
        $process.WaitForExit()
        $errorText = $errorTask.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { throw $errorText }
        $watch.Stop()
        [PSCustomObject]@{
            Mode = $case.Name
            SourceMiB = $SampleMiB
            ReceivedMiB = [math]::Round($received / 1MB, 2)
            Seconds = [math]::Round($watch.Elapsed.TotalSeconds, 2)
            SourceMiBPerSecond = [math]::Round($SampleMiB / $watch.Elapsed.TotalSeconds, 2)
        } | ConvertTo-Json -Compress
    }
    finally {
        if (-not $process.HasExited) { $process.Kill() }
        $process.Dispose()
    }
}
