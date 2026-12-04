param([Parameter(Mandatory=$true)][string]$Port,[int]$Attempts=8)
$ErrorActionPreference='Stop'
$serialProbe=[IO.Ports.SerialPort]::new($Port,9600,[IO.Ports.Parity]::None,8,[IO.Ports.StopBits]::One)
$serialProbe.DtrEnable=$true
$serialProbe.RtsEnable=$true
$serialProbe.ReadTimeout=1000
$serialProbe.WriteTimeout=1000
[byte[]]$readRequest=0x01,0x04,0x00,0x00,0x00,0x08,0xF1,0xCC
$probeResults=@()
try {
    $serialProbe.Open()
    Start-Sleep -Milliseconds 300
    for($probeIndex=0;$probeIndex -lt $Attempts;$probeIndex++) {
        $serialProbe.DiscardInBuffer()
        $serialProbe.Write($readRequest,0,$readRequest.Length)
        $probeBytes=[Collections.Generic.List[byte]]::new()
        $probeTimer=[Diagnostics.Stopwatch]::StartNew()
        while($probeTimer.ElapsedMilliseconds -lt 1200) {
            if($serialProbe.BytesToRead -gt 0) {
                $probeBuffer=New-Object byte[] $serialProbe.BytesToRead
                $probeCount=$serialProbe.Read($probeBuffer,0,$probeBuffer.Length)
                for($probeByte=0;$probeByte -lt $probeCount;$probeByte++) {$probeBytes.Add($probeBuffer[$probeByte])}
            }
            Start-Sleep -Milliseconds 10
        }
        $probeResults += [pscustomobject]@{time=(Get-Date -Format o);port=$Port;request=[BitConverter]::ToString($readRequest);bytes=$probeBytes.Count;response=[BitConverter]::ToString($probeBytes.ToArray())}
    }
} finally {$serialProbe.Dispose()}
$probeResults | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $PSScriptRoot '..\acceptance\readonly-com11.json') -Encoding utf8
$probeResults | ConvertTo-Json -Depth 4
