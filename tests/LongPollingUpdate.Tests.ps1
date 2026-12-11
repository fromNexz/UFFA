param([string]$Repository=(Split-Path $PSScriptRoot -Parent))
$ErrorActionPreference='Stop'
$path=Join-Path $Repository 'maintenance/Atualizar-InfraMonitor-Web.ps1'
$e=$null;$t=$null;[void][Management.Automation.Language.Parser]::ParseFile($path,[ref]$t,[ref]$e)
if ($e) { throw ($e|Out-String) }
. $path
function Check([string]$Name,[bool]$Ok){if(!$Ok){throw "FAIL $Name"};Write-Host "PASS $Name"}
function Refused([scriptblock]$Body){try{&$Body|Out-Null;return $false}catch{return $true}}
$empty=[pscustomobject]@{schema_version=2;pending_commands=@()}
$busy=[pscustomobject]@{schema_version=2;pending_commands=@([pscustomobject]@{id='pending'})}
Check 'Empty immediate backend cannot install hot-loop client' (Refused { Test-LongPollResponse $empty 0.2 })
Check 'Authenticated idle wait allows update' ((Test-LongPollResponse $empty 24.8) -eq 'Ready')
Check 'Pending commands do not prove wait support' ((Test-LongPollResponse $busy 0.1) -eq 'Busy')
Check 'Invalid schema rejected' (Refused { Test-LongPollResponse ([pscustomobject]@{schema_version=1;pending_commands=@()}) 25 })
Check 'Missing command queue rejected' (Refused { Test-LongPollResponse ([pscustomobject]@{schema_version=2}) 25 })
Check 'Installed version is idempotent' ((Get-WebUpdateDecision '2.2.3' '2.2.3' $true $true) -eq 'Current')
Check 'Existing 2.2.1 agents upgrade' ((Get-WebUpdateDecision '2.2.1' '2.2.3' $true $true) -eq 'Update')
Check 'Missing identity cannot enroll a new host' (Refused { Get-WebUpdateDecision '2.2.1' '2.2.3' $true $false })
Check 'Existing long poll 2.2.2 agents upgrade without downgrade' ((Get-WebUpdateDecision '2.2.2' '2.2.3' $true $true) -eq 'Update')
Check 'Installed 2.2.3 agents upgrade to 2.3.0' ((Get-WebUpdateDecision '2.2.3' '2.3.0' $true $true) -eq 'Update')
Check 'Installed 2.3.0 agents upgrade to 2.3.1' ((Get-WebUpdateDecision '2.3.0' '2.3.1' $true $true) -eq 'Update')
Check 'Installed 2.3.1 agents are idempotent' ((Get-WebUpdateDecision '2.3.1' '2.3.1' $true $true) -eq 'Current')
$raw=Get-Content -Raw $path
Check 'Updater targets the 2.3.1 package' (($raw -match 'InfraMonitor-2\.3\.1\.zip') -and ($raw -match "manifest\.version -ne '2\.3\.1'"))
$pinPattern='\$sha=''[0-9a-f]{64}'''
Check 'Updater pins the immutable package commit' (($raw -match 'raw\.githubusercontent\.com/fromNexz/UFFA/[0-9a-f]{40}/dist/') -and ($raw -match $pinPattern))
Check 'Updater warns about the carga allowlist' ($raw -match 'carga\.json')
$appManifest=Get-Content -Raw (Join-Path $Repository 'agent/app.manifest')
Check 'Application manifest carries no application identity' ($appManifest -notmatch 'assemblyIdentity')
Check 'Release build passes the explicit manifest' ((Get-Content -Raw (Join-Path $Repository 'scripts/Build-Release.ps1')) -match '/win32manifest:')
Write-Host '16 testes passaram. Nenhum servico Windows foi alterado.'
