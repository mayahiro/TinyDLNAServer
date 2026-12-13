param([Parameter(Mandatory)][string]$Executable)

$ErrorActionPreference = 'Stop'
$folder = [System.IO.Directory]::CreateTempSubdirectory('tiny-dlna-smoke-').FullName
$process = $null
try {
    $app = Join-Path $folder 'TinyDLNAServer.exe'
    Copy-Item -LiteralPath $Executable -Destination $app
    $videos = New-Item -ItemType Directory -Path (Join-Path $folder 'videos')
    [System.IO.File]::WriteAllText((Join-Path $videos.FullName 'sample.mp4'), '0123456789')
    $socket = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
    $socket.Start()
    $port = $socket.LocalEndpoint.Port
    $socket.Stop()
    $config = @{
        friendlyName = 'Local smoke test'
        shares = @(@{ name = 'Video'; path = 'videos' })
        network = @{ mode = 'explicit'; bindAddresses = @('127.0.0.1'); port = $port }
    }
    $config | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $folder 'config.jsonc') -Encoding utf8NoBOM
    $process = Start-Process -FilePath $app -ArgumentList '--console' -WorkingDirectory $folder -PassThru
    $base = "http://127.0.0.1:$port"
    function Get-BrowseResult([string]$ObjectId) {
        $xml = @"
<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body>
<u:Browse xmlns:u="urn:schemas-upnp-org:service:ContentDirectory:1">
<ObjectID>$ObjectId</ObjectID><BrowseFlag>BrowseDirectChildren</BrowseFlag>
<Filter>*</Filter><StartingIndex>0</StartingIndex><RequestedCount>0</RequestedCount><SortCriteria/>
</u:Browse></s:Body></s:Envelope>
"@
        $response = Invoke-WebRequest "$base/control/ContentDirectory" -Method Post -Body $xml -ContentType 'text/xml' -NoProxy -TimeoutSec 3
        $soap = [xml]$response.Content
        return [xml]$soap.Envelope.Body.BrowseResponse.Result
    }

    $id = $null
    for ($i = 0; $i -lt 60; $i++) {
        if ($process.HasExited) { throw "Unexpected process exit $($process.ExitCode)" }
        try {
            $device = [xml](Invoke-WebRequest "$base/device.xml" -NoProxy -TimeoutSec 2).Content
            if ($device.root.device.friendlyName -eq 'Local smoke test') {
                $id = (Get-BrowseResult '0').'DIDL-Lite'.container.id
                if ($id) { break }
            }
        } catch { $lastFailure = $_ }
        Start-Sleep -Milliseconds 250
    }

    if (-not $id) { throw "No shared folder. $lastFailure" }
    $head = Invoke-WebRequest "$base/device.xml" -Method Head -NoProxy -TimeoutSec 3
    if ($head.StatusCode -ne 200 -or [long]($head.Headers['Content-Length'] -join '') -le 0) {
        throw 'Unexpected device description HEAD response'
    }
    $url = (Get-BrowseResult $id).'DIDL-Lite'.item.res.InnerText
    if (-not $url.StartsWith("$base/media/")) { throw 'Unexpected media URL' }
    $headers = @{ Range = 'bytes=2-5'; 'transferMode.dlna.org' = 'Background' }
    $result = Invoke-WebRequest $url -Headers $headers -NoProxy -TimeoutSec 5
    if (($result.Headers['transferMode.dlna.org'] -join '') -cne 'Background') {
        throw 'Unexpected transfer mode'
    }
    if ($result.StatusCode -ne 206 -or [Text.Encoding]::ASCII.GetString($result.Content) -ne '2345') {
        throw 'Unexpected range response'
    }
} finally {
    if ($process -and -not $process.HasExited) {
        Stop-Process -Id $process.Id
        $process.WaitForExit()
    }
    Remove-Item -LiteralPath $folder -Recurse -Force
}
