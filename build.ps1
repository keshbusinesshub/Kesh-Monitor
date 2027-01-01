# Builds KeshServer.exe with the C# compiler that is part of Windows. Nothing to download.
param([string]$out = (Join-Path $PSScriptRoot 'dist'))
$ErrorActionPreference = 'Stop'
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$src = Join-Path $PSScriptRoot 'src'
$obj = Join-Path $PSScriptRoot 'obj'
New-Item -ItemType Directory -Force $obj, $out | Out-Null

$common = '/nologo', '/target:winexe', '/optimize+', '/platform:anycpu', '/warn:4', '/codepage:65001',
    '/r:System.dll', '/r:System.Security.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', '/r:System.ServiceProcess.dll', '/r:Microsoft.CSharp.dll'

& $csc $common /unsafe "/out:$obj\KeshClient.exe" "/win32icon:$src\kesh.ico" "/win32manifest:$src\client.manifest" "$src\Shared.cs" "$src\Chat.cs" "$src\ChatUi.cs" "$src\Team.cs" "$src\Jobs.cs" "$src\Updater.cs" "$src\Client.cs"
if ($LASTEXITCODE) { throw 'Client build failed' }

# The client goes inside the server program, which writes it out with "Create client setup".
& $csc $common "/out:$out\KeshServer.exe" "/win32icon:$src\kesh.ico" "/win32manifest:$src\server.manifest" `
    "/resource:$obj\KeshClient.exe,KeshClient.exe" "/resource:$src\kesh.ico,kesh.ico" "$src\Shared.cs" "$src\Chat.cs" "$src\ChatUi.cs" "$src\Server.cs" "$src\Setup.cs" "$src\Msi.cs" "$src\Jobs.cs" "$src\Accounts.cs" "$src\UpdatePanel.cs" "$src\Login.cs" "$src\Groups.cs" "$src\Panel.cs"
if ($LASTEXITCODE) { throw 'Server build failed' }

# The installer is the same program: under this name it opens as the setup.
Copy-Item "$out\KeshServer.exe" "$out\KeshAdminSetup.exe" -Force

Get-Item "$obj\KeshClient.exe", "$out\KeshServer.exe", "$out\KeshAdminSetup.exe" | ForEach-Object { '{0}  {1:N0} KB' -f $_.Name, ($_.Length / 1KB) }
