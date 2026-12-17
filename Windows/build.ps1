$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    dotnet restore Airglide.csproj --source https://api.nuget.org/v3/index.json
    if ($LASTEXITCODE -ne 0) { throw 'Restore failed' }
    dotnet publish Airglide.csproj -c Release --no-restore -o dist
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }
    Copy-Item LICENSE, THIRD-PARTY-NOTICES.txt, README.md, Get-Media.ps1 dist -Force

    # whisper-cli.exe needs the Visual C++ runtime. Shipping it app-local in runtime\ means it runs on a PC
    # without the redistributable installed. The files come from this machine's Visual Studio redist folder.
    $runtimeFiles = 'msvcp140.dll', 'vcruntime140.dll', 'vcruntime140_1.dll', 'vcomp140.dll'
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    $redist = $null
    if (Test-Path $vswhere) {
        foreach ($studio in & $vswhere -all -products * -property installationPath) {
            $msvc = Join-Path $studio 'VC\Redist\MSVC'
            if (!(Test-Path $msvc)) { continue }
            $redist = Get-ChildItem $msvc -Directory | Where-Object { $_.Name -match '^\d+(\.\d+)+$' } |
                Sort-Object { [version]$_.Name } -Descending |
                Where-Object { (Test-Path "$($_.FullName)\x64\Microsoft.VC143.CRT") -and (Test-Path "$($_.FullName)\x64\Microsoft.VC143.OpenMP") } |
                Select-Object -First 1
            if ($redist) { break }
        }
    }
    if ($redist) {
        $sources = foreach ($name in $runtimeFiles) {
            Get-ChildItem "$($redist.FullName)\x64\Microsoft.VC143.CRT\$name", "$($redist.FullName)\x64\Microsoft.VC143.OpenMP\$name" -ErrorAction SilentlyContinue | Select-Object -First 1
        }
        if (@($sources).Count -eq $runtimeFiles.Count) {
            New-Item -ItemType Directory -Path dist\runtime -Force | Out-Null
            Copy-Item $sources.FullName dist\runtime -Force
            Write-Host "Copied the Visual C++ runtime $($redist.Name) into dist\runtime"
        } else {
            Write-Host "Skipped the Visual C++ runtime: $($redist.FullName) lacks some of $($runtimeFiles -join ', ')"
        }
    } else {
        Write-Host 'Skipped the Visual C++ runtime: no Visual Studio redist folder (VC\Redist\MSVC\<version>\x64\Microsoft.VC143.CRT and Microsoft.VC143.OpenMP) on this machine. whisper-cli.exe then needs the Visual C++ Redistributable installed.'
    }
} finally {
    Pop-Location
}
