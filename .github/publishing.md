# Publishing Varcom

Varcom is one NuGet package: the net10.0 runtime and source generator. The version is set in
Core/Core.csproj; keep README and CHANGELOG in sync. assets/icon.png is embedded in the package.

## Build locally

```sh
dotnet pack Core/Core.csproj -c Release -o artifacts/packages
```

This creates Varcom.<version>.nupkg and matching .snupkg symbols.

## Verify the package

Run the packaged README quick start with Bash, unzip and the .NET 10 SDK.

```sh
version="$(dotnet msbuild Core/Core.csproj -getProperty:PackageVersion)"
bash Tests/package-smoke.sh "artifacts/packages/Varcom.$version.nupkg"
```

The test creates a temporary console project with a clean NuGet cache and a local
feed containing only the selected package. It builds with warnings as errors and
checks the final player position. Update the expected position if the example changes.

## One-time setup

1. Confirm your nuget.org account may publish the Varcom package ID.
2. Set the GitHub repository variable NUGET_USER to your NuGet username.
3. In NuGet Trusted Publishing, configure repository owner UnknownProgers, repository Varcom
   and workflow filename publish.yml. Leave the environment unset; this workflow does not use one.

Authentication uses GitHub OIDC and a short-lived NuGet key, as described in
[NuGet Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing).

## Release

The single .github/workflows/publish.yml workflow runs tests and builds packages on pushes
to master, on pull requests and on version tags. It runs the packaged quick start
before uploading the package and symbols. A failed check blocks publication.

After committing and pushing a release candidate, create and push a matching version tag:

```sh
version="$(dotnet msbuild Core/Core.csproj -getProperty:PackageVersion)"
git tag "v$version"
git push origin "v$version"
```

A v* tag must exactly match the project version. The workflow tests and packs the tagged
commit, publishes the same packages to NuGet, and creates a GitHub Release with .nupkg and
.snupkg attachments. Versions containing a hyphen create a GitHub prerelease. Reruns skip
existing NuGet versions and update GitHub Release attachments.

Ordinary branch pushes and pull requests never publish. No tag or remote release is created
by the local preparation itself.
