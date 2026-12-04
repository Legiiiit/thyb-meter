param([string]$Port='COM11')
$ErrorActionPreference='Stop'
$lineResults=@()
[byte[]]$readFrame=0x01,0x04,0x00,0x00,0x00,0x08,0xF1,0xCC
foreach($lineState in @(@($true,$true),@($false,$false),@($true,$false),@($false,$true))) {
    $lineProbe=[IO.Ports.SerialPort]::new($Port,9600,[IO.Ports.Parity]::None,8,[IO.Ports.StopBits]::One)
    $lineProbe.DtrEnable=$lineState[0]
    $lineProbe.RtsEnable=$lineState[1]
    $lineProbe.WriteTimeout=1000
    $lineProbe.ReadTimeout=1000
    try {
        $lineProbe.Open()
        Start-Sleep -Milliseconds 250
        for($lineAttempt=0;$lineAttempt -lt 2;$lineAttempt++) {
            $lineProbe.DiscardInBuffer()
            $lineProbe.Write($readFrame,0,$readFrame.Length)
            $lineBytes=[Collections.Generic.List[byte]]::new()
            $lineTimer=[Diagnostics.Stopwatch]::StartNew()
            while($lineTimer.ElapsedMilliseconds -lt 1200) {
                if($lineProbe.BytesToRead -gt 0) {
                    $lineBuffer=New-Object byte[] $lineProbe.BytesToRead
                    $lineCount=$lineProbe.Read($lineBuffer,0,$lineBuffer.Length)
                    for($lineOffset=0;$lineOffset -lt $lineCount;$lineOffset++) {$lineBytes.Add($lineBuffer[$lineOffset])}
                }
                Start-Sleep -Milliseconds 10
            }
            $lineResults += [pscustomobject]@{time=(Get-Date -Format o);port=$Port;dtr=$lineProbe.DtrEnable;rts=$lineProbe.RtsEnable;bytes=$lineBytes.Count;response=[BitConverter]::ToString($lineBytes.ToArray())}
        }
    } finally {$lineProbe.Dispose()}
}
$lineResults | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $PSScriptRoot '..\acceptance\recurrence-20261026-1758\control-lines.json') -Encoding utf8
$lineResults | ConvertTo-Json -Depth 4
