#!/usr/bin/env bash
set -euo pipefail

sample=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$sample/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir "$work/feed"
dotnet pack "$root/src/Neo.Cli" -c Release -o "$work/feed"
cp -R "$sample"/{Contracts,Bridge,Host} "$work/"
cd "$work"
export NUGET_PACKAGES="$work/packages"
cat > NuGet.Config <<'CONFIG'
<configuration>
  <packageSources>
    <clear />
    <add key="sample" value="./feed" />
  </packageSources>
</configuration>
CONFIG
dotnet pack Contracts/Contracts.csproj -o feed
dotnet pack Bridge/Bridge.neoproj -o feed
dotnet run --project Host/Host.csproj
