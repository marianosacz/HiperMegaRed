# MS: 2026-12-22: install.ps1 instala/actualiza HiperMegaRed; con -Uninstall lo quita.
# Compatible con Windows PowerShell 5.1. Solo ASCII (sin tildes) para evitar problemas de codificacion.
param(
    [switch]$Uninstall,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$AppName      = 'HiperMegaRed'
$InstallDir   = Join-Path $env:LOCALAPPDATA 'Programs\HiperMegaRed'
$InstalledExe = Join-Path $InstallDir 'HiperMegaRed.exe'
$DataDir      = Join-Path $env:LOCALAPPDATA 'HiperMegaRed'
$ShortcutPath = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\HiperMegaRed.lnk'
$RunKey       = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'

# Procesos de HiperMegaRed cuyo ejecutable es el instalado (no otras copias).
function Get-InstalledProcesses {
    foreach ($p in @(Get-Process -Name $AppName -ErrorAction SilentlyContinue)) {
        $path = $null
        try { $path = $p.Path } catch { $path = $null }
        if ($path -eq $InstalledExe) { $p }
    }
}

function Stop-InstalledApp {
    $procs = @(Get-InstalledProcesses)
    if ($procs.Count -eq 0) { return }
    Write-Host 'Cerrando HiperMegaRed en ejecucion...'
    # MS: 2026-12-22: la app vive oculta en la bandeja (CloseMainWindow no hace nada); se le avisa por el evento de salida de App.cs.
    # Cierra sola en pocos segundos; si no, a los 15 se la fuerza.
    $evt = $null
    $signaled = [System.Threading.EventWaitHandle]::TryOpenExisting('Local\HiperMegaRed-4c1d7e-exit', [ref]$evt)
    if ($signaled) { try { [void]$evt.Set() } finally { $evt.Dispose() } }
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline -and @(Get-InstalledProcesses).Count -gt 0) {
        Start-Sleep -Milliseconds 200
    }
    foreach ($p in @(Get-InstalledProcesses)) {
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
    }
    $deadline = (Get-Date).AddSeconds(5)
    while ((Get-Date) -lt $deadline -and @(Get-InstalledProcesses).Count -gt 0) {
        Start-Sleep -Milliseconds 200
    }
    if (@(Get-InstalledProcesses).Count -gt 0) {
        throw 'No se pudo cerrar HiperMegaRed. Cerralo manualmente e intenta de nuevo.'
    }
}

function Test-RunValue {
    return ($null -ne (Get-ItemProperty -Path $RunKey -Name $AppName -ErrorAction SilentlyContinue))
}

# Hay mejoras aplicadas si cambios.json guarda algun valor original. Al deshacer queda el archivo con todo en null.
function Test-PendingTweaks {
    $file = Join-Path $DataDir 'cambios.json'
    if (-not (Test-Path -LiteralPath $file)) { return $false }
    try { $saved = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json } catch { return $true }
    if ($null -eq $saved) { return $false }
    return @($saved.PSObject.Properties | Where-Object { $null -ne $_.Value }).Count -gt 0
}

function New-AppShortcut {
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $ShortcutPath) | Out-Null
    $shell = New-Object -ComObject WScript.Shell
    try {
        $lnk = $shell.CreateShortcut($ShortcutPath)
        $lnk.TargetPath = $InstalledExe
        $lnk.WorkingDirectory = $InstallDir
        $lnk.IconLocation = "$InstalledExe,0"
        $lnk.Description = 'HiperMegaRed - estado y velocidad de tu internet'
        $lnk.Save()
        # MS: 2026-12-22: el exe conserva su ruta: sin esto el Explorador sigue mostrando el icono viejo de su cache.
        & "$env:SystemRoot\System32\ie4uinit.exe" -show
    }
    finally {
        [void][System.Runtime.InteropServices.Marshal]::ReleaseComObject($shell)
    }
}

function Install-App {
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($null -eq $dotnet) {
        throw 'No se encontro dotnet en el PATH. Instala el SDK de .NET e intenta de nuevo.'
    }

    $publishDir = Join-Path $PSScriptRoot 'bin\publish'
    Write-Host 'Compilando (dotnet publish)...'
    & dotnet publish "$PSScriptRoot\HiperMegaRed.csproj" -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o "$publishDir"
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish fallo (codigo $LASTEXITCODE)."
    }
    $built = Join-Path $publishDir 'HiperMegaRed.exe'
    if (-not (Test-Path -LiteralPath $built)) {
        throw "No se genero el ejecutable en $built."
    }

    $isUpdate = Test-Path $InstalledExe
    Stop-InstalledApp

    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    Copy-Item -LiteralPath $built -Destination $InstalledExe -Force

    New-AppShortcut

    # Solo se reapunta el inicio con Windows si ya estaba activado; no se crea aqui.
    if (Test-RunValue) {
        Set-ItemProperty -Path $RunKey -Name $AppName -Value "`"$InstalledExe`" --tray"
    }

    # Al actualizar vuelve a la bandeja: la ventana no tiene que aparecer encima de lo que la persona esta haciendo.
    if ($isUpdate) { Start-Process -FilePath $InstalledExe -ArgumentList '--tray' } else { Start-Process -FilePath $InstalledExe }

    Write-Host ''
    Write-Host 'HiperMegaRed instalado correctamente.'
    Write-Host "  Ruta:    $InstalledExe"
    Write-Host "  Acceso:  $ShortcutPath"
    Write-Host ''
    Write-Host 'Para abrirlo: busca "HiperMegaRed" en el menu Inicio,'
    Write-Host 'o usa el icono junto al reloj (si no lo ves, mira en la flecha ^ de la barra de tareas).'
}

function Uninstall-App {
    if (Test-PendingTweaks) {
        if (-not $Force) {
            throw 'Hay mejoras aplicadas (cambios.json). Conviene deshacerlas desde Optimizar en HiperMegaRed antes de desinstalar. Si igual queres desinstalar, usa -Force.'
        }
        Write-Host 'Aviso: hay mejoras aplicadas que no se deshicieron. Se desinstala igual (-Force).' -ForegroundColor Yellow
    }

    Stop-InstalledApp

    # cmdkey no tiene modo silencioso y falla si la credencial no existe: por eso va por cmd y no se mira el codigo de salida.
    cmd.exe /d /c "cmdkey /delete:HiperMegaRed/modem >nul 2>&1"

    if (Test-Path -LiteralPath $ShortcutPath) {
        Remove-Item -LiteralPath $ShortcutPath -Force
    }

    if (Test-RunValue) {
        Remove-ItemProperty -Path $RunKey -Name $AppName -Force
    }

    if (Test-Path -LiteralPath $InstallDir) {
        Remove-Item -LiteralPath $InstallDir -Recurse -Force
    }

    Write-Host 'HiperMegaRed desinstalado.'
    Write-Host "Tu historial y ajustes siguen en: $DataDir"
    Write-Host '  (si no los queres, borra esa carpeta a mano).'
}

try {
    if ($Uninstall) {
        Uninstall-App
    }
    else {
        Install-App
    }
}
catch {
    Write-Host "Error: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
