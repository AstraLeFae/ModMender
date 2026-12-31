#!/bin/bash
# Builds and runs the tests with the Roslyn compiler of Visual Studio Build Tools, no .NET SDK needed.
set -e
cd "$(dirname "$0")"
CSC="/c/Program Files (x86)/Microsoft Visual Studio/18/BuildTools/MSBuild/Current/Bin/Roslyn/csc.exe"
RT="$(cygpath -m "$APPDATA")/XIVLauncher/runtime/shared/Microsoft.NETCore.App/10.0.14"
HOOKS="$(cygpath -m "$APPDATA")/XIVLauncher/addon/Hooks/dev"
OUT=bin/tests; mkdir -p $OUT
{ echo "-nologo -nostdlib+ -langversion:latest -nullable:enable -unsafe+ -optimize+ -debug:portable -target:exe -preferreduilang:en-US"
  echo "-out:$OUT/Tests.dll"
  find "$RT" -maxdepth 1 \( -name 'System*.dll' -o -name 'Microsoft.*.dll' -o -name mscorlib.dll -o -name netstandard.dll \) ! -name '*Native*' ! -name 'Microsoft.DiaSym*' | sed 's/.*/-r:"&"/'
  for d in Lumina BCnEncoder CommunityToolkit.HighPerformance Microsoft.Extensions.ObjectPool; do echo "-r:\"$HOOKS/$d.dll\""; cp "$HOOKS/$d.dll" $OUT/; done
  ls Core/*.cs Tests/*.cs; } > $OUT/build.rsp
MSYS_NO_PATHCONV=1 "$CSC" -noconfig @$OUT/build.rsp
echo '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' > $OUT/Tests.runtimeconfig.json
