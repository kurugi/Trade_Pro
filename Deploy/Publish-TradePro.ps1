param(
    [Parameter(Mandatory = $true)]
    [string]$DatabaseBackup,
    [Parameter(Mandatory = $true)]
    [string]$PostgresHome,
    [Parameter(Mandatory = $true)]
    [string]$VcRuntimeDirectory
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath([IO.Path]::Combine($PSScriptRoot, '..'))
$backup = [IO.Path]::GetFullPath($DatabaseBackup)
$pgBin = [IO.Path]::Combine($PostgresHome, 'bin')
$catalog = & ([IO.Path]::Combine($pgBin, 'pg_restore.exe')) --list $backup
if ($LASTEXITCODE -ne 0 -or !($catalog -match '^;\s+dbname:\s+trade_db\s*$')) {
    throw 'Use a pg_dump custom-format backup of the trade_db database.'
}

$buildRoot = [IO.Path]::Combine($root, 'TradePro', 'obj', 'BundlePublish')
$stage = [IO.Path]::Combine($buildRoot, [Guid]::NewGuid().ToString('N'))
$app = [IO.Path]::Combine($stage, 'TradePro')
$bundledPostgres = [IO.Path]::Combine($app, 'database', 'postgresql')
$outDir = [IO.Path]::Combine($root, 'publish')
$zipName = 'TradePro-win-x64-DB-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.zip'
$temporaryZip = [IO.Path]::Combine($stage, $zipName)
$finalZip = [IO.Path]::Combine($outDir, $zipName)

try {
    [void][IO.Directory]::CreateDirectory($app)
    $project = [IO.Path]::Combine($root, 'TradePro', 'TradePro.csproj')
    dotnet publish $project -c Release -r win-x64 --self-contained true -p:BundlePostgres=true -p:DebugType=None -p:DebugSymbols=false -o $app
    if ($LASTEXITCODE -ne 0) { throw 'TradePro publish failed.' }

    $bin = [IO.Path]::Combine($bundledPostgres, 'bin')
    $lib = [IO.Path]::Combine($bundledPostgres, 'lib')
    [void][IO.Directory]::CreateDirectory($bin)
    [void][IO.Directory]::CreateDirectory($lib)
    $pgFiles = @(
        'initdb.exe', 'pg_ctl.exe', 'postgres.exe', 'pg_restore.exe',
        'icudt77.dll', 'icuin77.dll', 'icuuc77.dll',
        'libcrypto-3-x64.dll', 'libiconv-2.dll', 'libintl-9.dll',
        'liblz4.dll', 'libpq.dll', 'libssl-3-x64.dll', 'libwinpthread-1.dll',
        'libxml2.dll', 'libzstd.dll', 'zlib1.dll'
    )
    foreach ($file in $pgFiles) {
        [IO.File]::Copy([IO.Path]::Combine($pgBin, $file), [IO.Path]::Combine($bin, $file))
    }
    foreach ($file in @('dict_snowball.dll', 'plpgsql.dll', 'utf8_and_win.dll')) {
        [IO.File]::Copy([IO.Path]::Combine($PostgresHome, 'lib', $file), [IO.Path]::Combine($lib, $file))
    }
    foreach ($file in @('msvcp140.dll', 'vcruntime140.dll', 'vcruntime140_1.dll')) {
        [IO.File]::Copy([IO.Path]::Combine($VcRuntimeDirectory, $file), [IO.Path]::Combine($bin, $file))
    }

    $shared = [IO.Path]::Combine($PostgresHome, 'share')
    foreach ($file in [IO.Directory]::EnumerateFiles($shared, '*', [IO.SearchOption]::AllDirectories)) {
        $destination = [IO.Path]::Combine($bundledPostgres, 'share', $file.Substring($shared.Length + 1))
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
        [IO.File]::Copy($file, $destination)
    }

    [IO.File]::Copy($backup, [IO.Path]::Combine($app, 'database', 'trade_db.backup'))
    $readme = [IO.File]::ReadAllText([IO.Path]::Combine($PSScriptRoot, 'README.ko.txt'))
    [IO.File]::WriteAllText([IO.Path]::Combine($app, 'README.ko.txt'), $readme, [Text.UTF8Encoding]::new($true))

    $licenses = [IO.Path]::Combine($app, 'Licenses')
    [void][IO.Directory]::CreateDirectory($licenses)
    foreach ($file in [IO.Directory]::EnumerateFiles([IO.Path]::Combine($PSScriptRoot, 'Licenses'), '*.txt')) {
        [IO.File]::Copy($file, [IO.Path]::Combine($licenses, [IO.Path]::GetFileName($file)))
    }
    foreach ($file in @('server_license.txt', 'commandlinetools_3rd_party_licenses.txt')) {
        [IO.File]::Copy([IO.Path]::Combine($PostgresHome, $file), [IO.Path]::Combine($licenses, "PostgreSQL-$file"))
    }
    $dotnetDirectory = [IO.Path]::GetDirectoryName((Get-Command dotnet -CommandType Application | Select-Object -First 1).Source)
    foreach ($file in @('LICENSE.txt', 'ThirdPartyNotices.txt')) {
        [IO.File]::Copy([IO.Path]::Combine($dotnetDirectory, $file), [IO.Path]::Combine($licenses, "dotnet-$file"))
    }

    [void][IO.Directory]::CreateDirectory($outDir)
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($app, $temporaryZip, [IO.Compression.CompressionLevel]::Optimal, $true)
    [IO.File]::Move($temporaryZip, $finalZip)
    $finalZip
} finally {
    $resolvedStage = [IO.Path]::GetFullPath($stage)
    if ($resolvedStage.StartsWith($buildRoot + '\', [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Directory]::Exists($resolvedStage)) {
        [IO.Directory]::Delete($resolvedStage, $true)
    }
}
