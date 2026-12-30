param([Parameter(Mandatory)][ValidateSet('x64','arm64')][string]$Arch)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$platform = if ($Arch -eq 'arm64') { 'ARM64' } else { 'x64' }
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'TTS/TTS.csproj'
$folder = Join-Path $root "artifacts/win-$Arch"
$zip = Join-Path $root "artifacts/TTS-win-$Arch-portable.zip"

# Never package a previous run's output.
if (Test-Path -LiteralPath $folder) { throw "Choose a clean output directory. Already exists at $folder" }
dotnet restore $project "-p:Platform=$platform" --locked-mode
if ($LASTEXITCODE -ne 0) { throw 'Dependency restore failed.' }
dotnet publish $project -c Release -r "win-$Arch" "-p:Platform=$platform" --no-restore -o $folder
if ($LASTEXITCODE -ne 0) { throw 'Native AOT publish failed.' }

# Include the app-local MSVC runtime for machines without Visual Studio or VC Redist.
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Redist.14.Latest -property installationPath
if (!$vs) { throw 'Missing Visual C++ redistributables.' }
$redist = Get-ChildItem -Path "$vs\VC\Redist\MSVC\*\$Arch\Microsoft.VC*.CRT" -Directory |
    Sort-Object { [version]$_.Parent.Parent.Name } -Descending | Select-Object -First 1
if (!$redist) { throw "No redistributable for $Arch." }
Copy-Item -Path "$($redist.FullName)\*.dll" -Destination $folder
Copy-Item -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.md') -Destination $folder
$assets = Get-Content -Raw (Join-Path $root 'TTS/obj/project.assets.json') | ConvertFrom-Json -AsHashtable
$packages = $assets.libraries.Values | Where-Object {
    $_.path -match '^(microsoft\.(windowsappsdk\.|windows\.ai\.|ml\.tokenizers/|web\.webview2/)|system\.numerics\.tensors/)'
} | ForEach-Object { $_.path }
foreach ($cache in $assets.packageFolders.Keys) {
    $runtime = "microsoft.netcore.app.runtime.win-$Arch"
    $runtimeVersion = $assets.libraries.Values | Where-Object { $_.path -like 'microsoft.dotnet.ilcompiler/*' } |
        ForEach-Object { $_.path.Split('/')[1] }
    foreach ($pkg in @($packages) + @("$runtime/$runtimeVersion")) {
        $source = Join-Path $cache $pkg
        if (!(Test-Path -LiteralPath $source -PathType Container)) { continue }
        $notices = Get-ChildItem -LiteralPath $source -File | Where-Object { $_.Name -match '^(LICENSE|NOTICE|THIRD.*NOTICES?)(\.txt)?$' }
        if ($notices) {
            $target = New-Item -ItemType Directory -Force -Path (Join-Path $folder "licenses/$pkg")
            $notices | Copy-Item -Destination $target.FullName
        }
    }
}
foreach ($name in @('TTS.exe','TTS.pri','Assets/Speech.ico','Assets/Speech.svg','Microsoft.UI.Xaml.dll','onnxruntime.dll',
                     'DirectML.dll','Microsoft.Windows.AI.MachineLearning.dll','vcruntime140.dll','msvcp140.dll')) {
    if (!(Test-Path -LiteralPath (Join-Path $folder $name) -PathType Leaf)) { throw "Missing $name" }
}
$files = Get-ChildItem -LiteralPath $folder -Recurse -File
$unexpected = $files | Where-Object {
    $_.Name -match '\.(onnx(\..*)?|safetensors|npy|gguf|pt|pth|part|wav|bin)$|^(vocab.json|merges.txt|coreclr.dll|TTS.dll|TTS.Core.dll)$' -or
    $_.FullName -match '[\\/]models[\\/]'
}
if ($unexpected) { throw "Model files or JIT runtime in publish directory: $unexpected" }

$exe = [IO.File]::OpenRead((Join-Path $folder 'TTS.exe'))
try {
    $reader = [System.Reflection.PortableExecutable.PEReader]::new($exe)
    $expected = if ($Arch -eq 'x64') { 'Amd64' } else { 'Arm64' }
    if ($reader.HasMetadata -or $reader.PEHeaders.CoffHeader.Machine.ToString() -ne $expected) {
        throw "Unexpected executable format. Expected Native AOT $Arch."
    }
    $reader.Dispose()
} finally { $exe.Dispose() }

$archive = [IO.Compression.ZipFile]::Open($zip, 'Create')
try {
    foreach ($file in $files) {
        if ($file.Extension -in @('.pdb','.map','.dbg','.lib','.exp')) { continue }
        $entry = [IO.Path]::GetRelativePath($folder, $file.FullName).Replace('\','/')
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $entry, 'Optimal')
    }
} finally { $archive.Dispose() }
Get-FileHash -Algorithm SHA256 -LiteralPath $zip | Format-List
