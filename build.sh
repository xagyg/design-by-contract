#!/usr/bin/env bash
# Packs the DesignByContract package into ./artifacts, then builds and tests the sample and tests against it.
set -euo pipefail
cd "$(dirname "$0")"
dotnet pack src/DesignByContract -c Release
# The samples restore from ./artifacts into ./.packages; drop the stale copy of our own package.
rm -rf ./.packages/designbycontract
dotnet test tests/DesignByContract.Analyzers.Tests -c Release
dotnet test tests/DesignByContract.Tests -c Release
