# Requires PowerShell 7 and the .NET 10 SDK. The predecessor must exist in the local Git history.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$predecessor = 'b736de6bbe5f535eff5dc4cc8692cd6c0e854620'
$repo = (Get-Item -LiteralPath $PSScriptRoot).Parent.Parent.FullName
$candidate = git -C $repo rev-parse HEAD
Write-Output "Rooms store rollback on $([Runtime.InteropServices.RuntimeInformation]::OSDescription), SDK $(dotnet --version)"
Write-Output "candidate $candidate -> predecessor $predecessor -> candidate $candidate -> predecessor"

$work = [IO.Directory]::CreateTempSubdirectory('poe-rooms-rollback-').FullName
try {
    $archive = Join-Path $work 'predecessor.zip'
    git -C $repo archive --format=zip "--output=$archive" $predecessor -- src/Poe.Contracts src/Poe.Collaboration.Engine src/Poe.Collaboration.Store src/Poe.Providers
    $prior = Join-Path $work 'predecessor'
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $prior)
    # AlphaRooms.cs stays out: the predecessor has no Alpha types.
    $reader = [IO.Directory]::CreateDirectory((Join-Path $prior 'tests/RoomStoreRollback')).FullName
    foreach ($name in @('RoomStoreRollback.csproj', 'Program.cs')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $reader
    }
    $state = Join-Path $work 'state'
    dotnet build $PSScriptRoot -c Release
    dotnet build $reader -c Release -p:Predecessor=true
    dotnet run --project $PSScriptRoot -c Release --no-build -- seed $state
    dotnet run --project $reader -c Release --no-build -- rollback $state
    dotnet run --project $PSScriptRoot -c Release --no-build -- forward $state
    dotnet run --project $reader -c Release --no-build -- drained $state
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}
