param(
    [ValidateSet('health','scan','job','prepare')][string]$Action = 'health',
    [string]$Job = '',
    [string[]]$Selection = @()
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Security
$settingsPath = Join-Path $env:LOCALAPPDATA 'Bommenkop/Publisher/settings.dat'
$clear = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($settingsPath),$null,[Security.Cryptography.DataProtectionScope]::CurrentUser)
try {
    $settings = [Text.Encoding]::UTF8.GetString($clear) | ConvertFrom-Json
    $headers = @{'X-Bommenkop-Publish-Key'=$settings.key}
    $uri = 'https://arcanoxis.com/bommenkop/control.php'
    if ($Action -eq 'job') {
        if ($Job -notmatch '^[0-9a-f]{32}$') { throw 'Invalid job identifier' }
        $reply = Invoke-RestMethod -Uri ($uri+'?job='+$Job) -Headers $headers -MaximumRedirection 0 -TimeoutSec 40
        if ($reply.state -eq 'complete') {
            $folder = Join-Path $PSScriptRoot '../../output/ios/native-cloud-worker'
            [IO.Directory]::CreateDirectory($folder) | Out-Null
            [IO.File]::WriteAllText((Join-Path $folder ('job-'+$Job+'.json')),($reply|ConvertTo-Json -Depth 40))
        }
        @{id=$reply.id;state=$reply.state;phase=$reply.phase;error=$reply.error;
          mods=@($reply.result.mods).Count;available=@($reply.result.mods|Where-Object available).Count;
          planId=$reply.result.planId;summary=$reply.result.summary} | ConvertTo-Json -Compress
    } elseif ($Action -eq 'health') {
        $reply=Invoke-RestMethod -Uri $uri -Headers $headers -MaximumRedirection 0 -TimeoutSec 40
        @{ready=$reply.ready;recoveryNeeded=$reply.recoveryNeeded;activeId=$reply.activeJob.id;
          activeState=$reply.activeJob.state;phase=$reply.activeJob.phase;mods=@($reply.lastScan.mods).Count} | ConvertTo-Json -Compress
    } else {
        $headers['Idempotency-Key']=[Guid]::NewGuid().ToString('N')
        $body=@{action=$Action}
        if ($Action -eq 'prepare') { $body.selections=$Selection }
        Invoke-RestMethod -Uri $uri -Headers $headers -Method Post -ContentType 'application/json' -Body ($body|ConvertTo-Json -Compress) -MaximumRedirection 0 -TimeoutSec 40 | ConvertTo-Json -Compress
    }
} finally {
    [Array]::Clear($clear,0,$clear.Length)
    $settings=$null; $headers=$null
}
