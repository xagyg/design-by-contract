# Packs the DesignByContract package into .\artifacts, then builds and tests the sample and tests against it.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
dotnet pack src/DesignByContract -c Release; if ($LASTEXITCODE) { exit $LASTEXITCODE }
# The samples restore from .\artifacts into .\.packages; drop the stale copy of our own package.
Remove-Item -Recurse -Force .\.packages\designbycontract -ErrorAction SilentlyContinue
dotnet test tests/DesignByContract.Analyzers.Tests -c Release; if ($LASTEXITCODE) { exit $LASTEXITCODE }
dotnet test tests/DesignByContract.Tests -c Release; if ($LASTEXITCODE) { exit $LASTEXITCODE }
