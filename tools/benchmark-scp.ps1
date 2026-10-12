param(
    [string]$HostName = 'managed-example',
    [string]$RemoteFile = '/srv/example/claude/sample-build/release/ttmux-0.4.1-x64-setup.exe'
)

$ErrorActionPreference = 'Stop'
$testDirectory = Join-Path ([IO.Path]::GetTempPath()) ("serversync-scp-test-" + [guid]::NewGuid().ToString('N'))
$testDirectory = (New-Item -ItemType Directory -Path $testDirectory).FullName
$quotedFile = "'" + $RemoteFile.Replace("'", "'\''") + "'"
try {
    foreach ($mode in @('SCP', 'SSH 原始流')) {
        $outputFile = Join-Path $testDirectory ($mode + '.bin')
        $info = New-Object Diagnostics.ProcessStartInfo
        $info.FileName = (Get-Command $(if ($mode -eq 'SCP') { 'scp.exe' } else { 'ssh.exe' })).Source
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        $options = '-o BatchMode=yes -o Compression=no -o ConnectTimeout=10'
        $info.Arguments = if ($mode -eq 'SCP') {
            "$options `"${HostName}:$RemoteFile`" `"$outputFile`""
        } else { "-T $options $HostName `"cat $quotedFile`"" }
        $process = New-Object Diagnostics.Process
        $process.StartInfo = $info
        $watch = [Diagnostics.Stopwatch]::StartNew()
        try {
            $process.Start() | Out-Null
            $errorTask = $process.StandardError.ReadToEndAsync()
            if ($mode -eq 'SCP') {
                $process.StandardOutput.ReadToEnd() | Out-Null
            } else {
                $stream = [IO.File]::Create($outputFile)
                try {
                    $buffer = New-Object byte[] 262144
                    while (($count = $process.StandardOutput.BaseStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                        $stream.Write($buffer, 0, $count)
                    }
                }
                finally { $stream.Dispose() }
            }
            $process.WaitForExit()
            $watch.Stop()
            if ($process.ExitCode -ne 0) { throw $errorTask.GetAwaiter().GetResult() }
            $size = (Get-Item -LiteralPath $outputFile).Length
            [PSCustomObject]@{
                Mode = $mode
                MiB = [math]::Round($size / 1MB, 2)
                Seconds = [math]::Round($watch.Elapsed.TotalSeconds, 2)
                MiBPerSecond = [math]::Round($size / 1MB / $watch.Elapsed.TotalSeconds, 2)
                SHA256 = (Get-FileHash -LiteralPath $outputFile).Hash
            } | ConvertTo-Json -Compress
        } finally {
            if (-not $process.HasExited) { $process.Kill() }
            $process.Dispose()
        }
        # 只删除刚创建的测速文件；不递归处理用户项目。
        Remove-Item -LiteralPath $outputFile -Force
    }
} finally {
    Remove-Item -LiteralPath $testDirectory -ErrorAction SilentlyContinue
}
