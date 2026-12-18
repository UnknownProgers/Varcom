#!/usr/bin/env bash
# Run the packaged README example against exactly one local NuGet package.
set -euo pipefail

package=${1:?Usage: bash Tests/package-smoke.sh path/to/Varcom.VERSION.nupkg}
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
mkdir "$work/feed"
cp "$package" "$work/feed/"
cp "$(dirname "$0")/../global.json" "$work/"
unzip -p "$package" README.md > "$work/README.md"
cd "$work"

awk '
    /^## / { quick = ($0 == "## Quick start") }
    quick && /^```csharp$/ { code = 1; next }
    code && /^```$/ { exit }
    code { print }
' README.md > Program.cs
if [[ ! -s Program.cs ]]; then
    echo "Missing C# example in the packaged README Quick start." >&2
    exit 1
fi

# Isolate both the feed and the package cache from previously installed versions.
export DOTNET_CLI_HOME="$work" DOTNET_NOLOGO=1
export NUGET_PACKAGES="$work/packages"
cat > NuGet.Config <<'XML'
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="./feed" />
  </packageSources>
</configuration>
XML
dotnet new console -n MoveGame -f net10.0 --no-restore
mv Program.cs MoveGame/Program.cs
cd MoveGame
# The console project needs only the installed .NET runtime targeting pack.
export DisableTransitiveFrameworkReferenceDownloads=true
dotnet add package Varcom --prerelease --source "$work/feed"
dotnet build -c Release --no-restore -m:1 -warnaserror
output=$(dotnet bin/Release/net10.0/MoveGame.dll)
if [[ "$output" != "60" ]]; then
    echo "Expected position 60, got '$output'." >&2
    exit 1
fi
echo "Packaged Quick start passed (position $output)."
