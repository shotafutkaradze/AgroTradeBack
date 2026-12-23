# Run with 64-bit Windows PowerShell as administrator on the API server.
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$UploadsPath = 'C:\AgroTradeData\uploads',
    [string]$PoolName
)

$ErrorActionPreference = 'Stop'
$iis = Join-Path $env:windir 'System32\inetsrv\Microsoft.Web.Administration.dll'
if (!(Test-Path -LiteralPath $iis)) { throw 'Run on the IIS server in 64-bit Windows PowerShell.' }
Add-Type -Path $iis
$manager = New-Object Microsoft.Web.Administration.ServerManager
try {
    if (!$PoolName) {
        $sites = @($manager.Sites | Where-Object {
            @($_.Bindings | Where-Object { $_.Host -eq 'api.fixtop.ge' }).Count -gt 0
        })
        if ($sites.Count -ne 1) { throw 'Cannot uniquely match api.fixtop.ge. Specify the API pool with -PoolName.' }
        $PoolName = $sites[0].Applications['/'].ApplicationPoolName
    }
    $pool = $manager.ApplicationPools[$PoolName]
    if (!$pool) { throw "Unknown IIS pool: $PoolName" }
    if ([string]$pool.ProcessModel.IdentityType -ne 'ApplicationPoolIdentity') {
        throw "Pool $PoolName uses a custom identity. Check the actual account in IIS before granting access."
    }
    $account = "IIS AppPool\$PoolName"
    $sid = ([System.Security.Principal.NTAccount]$account).Translate([System.Security.Principal.SecurityIdentifier])
} finally {
    $manager.Dispose()
}

$root = Get-Item -LiteralPath $UploadsPath
if (!$root.PSIsContainer -or $root.LinkType -or !$root.Parent) { throw 'Expected a local uploads directory.' }
$targets = foreach ($folder in 'products','categories') {
    $dir = Get-Item -LiteralPath (Join-Path $root.FullName $folder)
    if (!$dir.PSIsContainer -or $dir.LinkType) { throw "Unexpected directory: $folder" }
    $dir
}
foreach ($dir in $targets) {
    if ($PSCmdlet.ShouldProcess($dir.FullName, "Grant Modify to $account for this folder and its contents")) {
        & icacls.exe $dir.FullName /grant "*$($sid.Value):(OI)(CI)M"
        if ($LASTEXITCODE -ne 0) { throw "Grant failed for $($dir.FullName)" }
    }
}

# Migrated images can have inheritance disabled. Limit direct grants to image files.
foreach ($dir in $targets) {
    foreach ($file in Get-ChildItem -LiteralPath $dir.FullName -File) {
        if ($file.LinkType -or $file.Extension -notin '.png','.jpg','.jpeg','.webp','.gif') { continue }
        if ((Get-Acl -LiteralPath $file.FullName).AreAccessRulesProtected -and
            $PSCmdlet.ShouldProcess($file.FullName, "Grant Modify to $account on protected image")) {
            & icacls.exe $file.FullName /grant "*$($sid.Value):M"
            if ($LASTEXITCODE -ne 0) { throw "Grant failed for $($file.Name)" }
        }
    }
}
Write-Output "API identity: $account"
if (!$WhatIfPreference) { Write-Output 'Permissions updated. Retry the deletion in the media library.' }
