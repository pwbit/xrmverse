#!/usr/bin/env bash
# Checks the native plug-in packages before they are pushed (S.4c, Decision 9): the folder holds exactly Xrmd.Plugins and
# Xrmd.Plugins.Testing at the versions of their project files, each with its license, notice, README, project and repository
# URLs, its library and documentation, no Microsoft file and the expected dependencies; then a smoke test builds a plug-in and a
# program against the two packages, restored from the folder only, and runs the plug-in with the test kit.
#
# Usage: eng/check-plugin-packages.sh <folder of the .nupkg files>
set -euo pipefail

fail() {
  echo "check-plugin-packages: $*" >&2
  exit 1
}

[ "$#" -eq 1 ] || fail "usage: eng/check-plugin-packages.sh <folder of the .nupkg files>"
[ -d "$1" ] || fail "no folder $1"
dir="$(cd "$1" && pwd)"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
command -v unzip > /dev/null || fail "unzip is not installed"

notice="xrmverse is an independent project and is not affiliated with, endorsed by or sponsored by Microsoft. Microsoft, Dataverse, Dynamics 365 and Power Apps are trademarks of the Microsoft group of companies."

# The version of a project, from its project file.
version_of() {
  local version
  version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/src/$1/$1.csproj")"
  [ -n "$version" ] || fail "no <Version> in src/$1/$1.csproj"
  echo "$version"
}

plugins_version="$(version_of Xrmd.Plugins)"
testing_version="$(version_of Xrmd.Plugins.Testing)"
expected="Xrmd.Plugins.$plugins_version.nupkg
Xrmd.Plugins.Testing.$testing_version.nupkg"
found="$(cd "$dir" && find . -maxdepth 1 -name '*.nupkg' -printf '%f\n' | LC_ALL=C sort)"
[ "$found" = "$expected" ] || fail "expected exactly $(echo "$expected" | tr '\n' ' ')in $dir, found: $(echo "$found" | tr '\n' ' ')"

# check <id> <version> <expected dependency lines>
check() {
  local id="$1" version="$2" dependencies="$3"
  local package="$dir/$id.$version.nupkg"
  local files nuspec
  files="$(unzip -Z1 "$package")" || fail "$id: cannot read $package"
  nuspec="$(unzip -p "$package" "$id.nuspec")" || fail "$id: no $id.nuspec at the package root"

  has() { grep -qF -- "$1" <<< "$nuspec" || fail "$id: the nuspec has no $1"; }
  has "<id>$id</id>"
  has "<version>$version</version>"
  has '<license type="expression">Apache-2.0</license>'
  grep -F -- "<description>" <<< "$nuspec" | grep -qF -- "$notice" || fail "$id: the description has no notice"
  has "<readme>README.md</readme>"
  grep -qE '<projectUrl>https://xrmverse\.com/?</projectUrl>' <<< "$nuspec" || fail "$id: the nuspec has no <projectUrl>https://xrmverse.com</projectUrl>"
  grep -qE '<repository type="git" url="https://github\.com/pwbit/xrmverse"' <<< "$nuspec" || fail "$id: the nuspec has no repository URL"

  for file in NOTICE README.md "lib/net10.0/$id.dll" "lib/net10.0/$id.xml"; do
    grep -qxF -- "$file" <<< "$files" || fail "$id: the package has no $file"
  done
  unzip -p "$package" README.md | grep -qF -- "$notice" || fail "$id: README.md has no notice"
  if grep -qE '(^|/)Microsoft\.' <<< "$files"; then
    fail "$id: the package holds a Microsoft file: $(grep -E '(^|/)Microsoft\.' <<< "$files" | tr '\n' ' ')"
  fi

  local actual
  actual="$(grep -oE '<dependency [^>]*>' <<< "$nuspec" | sed -E 's/.* id="([^"]*)" version="([^"]*)".*/\1 \2/' || true)"
  # The lowest version of a dependency, "[1.0.0, )", may be written "1.0.0".
  actual="$(sed -E 's/ \[([^,]*), \)$/ \1/' <<< "$actual")"
  [ "$actual" = "$dependencies" ] || fail "$id: dependencies are '$(echo "$actual" | tr '\n' ' ')', expected '$dependencies'"
  echo "check-plugin-packages: $id $version: metadata, files and dependencies are right"
}

check Xrmd.Plugins "$plugins_version" ""
check Xrmd.Plugins.Testing "$testing_version" "Xrmd.Plugins $plugins_version"

# The smoke test: a plug-in library and a program that runs it with the kit, restored from the folder only.
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
cat > "$work/nuget.config" << XML
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="checked" value="$dir" />
  </packageSources>
</configuration>
XML
# No props or targets of the repository, and a package cache of its own, so the packages under test are the ones restored.
echo '<Project />' > "$work/Directory.Build.props"
echo '<Project />' > "$work/Directory.Build.targets"
export NUGET_PACKAGES="$work/packages" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

mkdir -p "$work/Smoke.Plugins" "$work/Smoke.Run"
cat > "$work/Smoke.Plugins/Smoke.Plugins.csproj" << XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Xrmd.Plugins" Version="$plugins_version" />
  </ItemGroup>
</Project>
XML
cat > "$work/Smoke.Plugins/SetAccountNumber.cs" << 'CS'
using Xrmd.Plugins;

namespace Smoke.Plugins;

public sealed class SetAccountNumber : IXrmPlugin
{
    public async Task ExecuteAsync(PluginContext context, CancellationToken cancellationToken)
    {
        if (context.Target is { } account && account.Get<string>("accountnumber") is null)
        {
            account["accountnumber"] = context.Configuration ?? "unassigned";
            await context.Records.CreateAsync(new Record("contact") { ["lastname"] = "Rowe" }, cancellationToken);
            context.Log.Write($"Account number set to {account["accountnumber"]}.");
        }
    }
}
CS
cat > "$work/Smoke.Run/Smoke.Run.csproj" << XML
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Xrmd.Plugins" Version="$plugins_version" />
    <PackageReference Include="Xrmd.Plugins.Testing" Version="$testing_version" />
    <ProjectReference Include="../Smoke.Plugins/Smoke.Plugins.csproj" />
  </ItemGroup>
</Project>
XML
cat > "$work/Smoke.Run/Program.cs" << 'CS'
using Smoke.Plugins;
using Xrmd.Plugins;
using Xrmd.Plugins.Testing;

var builder = new PluginContextBuilder("Create", PipelineStage.PreOperation)
    .Target(new Record("account") { ["name"] = "Alder Works" })
    .Configuration("AC-0001");
var context = builder.Build();

await PluginRunner.RunAsync<SetAccountNumber>(context);

var number = context.Target!.Get<string>("accountnumber");
var line = builder.Log.Lines.SingleOrDefault();
var contacts = builder.Records.Rows("contact").Count;
if (number != "AC-0001" || line != "Account number set to AC-0001." || contacts != 1)
{
    Console.Error.WriteLine($"unexpected run: accountnumber={number}, log={line}, contacts={contacts}");
    return 1;
}

Console.WriteLine("the plug-in ran with the test kit");
return 0;
CS

dotnet restore "$work/Smoke.Run/Smoke.Run.csproj" --configfile "$work/nuget.config" > "$work/restore.log" 2>&1 \
  || { cat "$work/restore.log" >&2; fail "the smoke test does not restore from $dir"; }
dotnet build "$work/Smoke.Run/Smoke.Run.csproj" --no-restore -c Release > "$work/build.log" 2>&1 \
  || { cat "$work/build.log" >&2; fail "the smoke test does not build"; }
output="$(dotnet run --project "$work/Smoke.Run/Smoke.Run.csproj" --no-build -c Release 2>&1)" \
  || { echo "$output" >&2; fail "the smoke test failed"; }
echo "check-plugin-packages: smoke test: $output"
echo "check-plugin-packages: ok"
