#!/bin/bash
# Builds the plugin with the Roslyn compiler of Visual Studio Build Tools, no .NET SDK needed.
set -e
cd "$(dirname "$0")"
CSC="/c/Program Files (x86)/Microsoft Visual Studio/18/BuildTools/MSBuild/Current/Bin/Roslyn/csc.exe"
RT="$(cygpath -m "$APPDATA")/XIVLauncher/runtime/shared/Microsoft.NETCore.App/10.0.14"
HOOKS="$(cygpath -m "$APPDATA")/XIVLauncher/addon/Hooks/dev"
OUT=bin/plugin; mkdir -p $OUT
{ echo "-nologo -nostdlib+ -langversion:latest -nullable:enable -unsafe+ -optimize+ -debug:portable -target:library -preferreduilang:en-US"
  echo "-out:$OUT/ModMender.dll"
  find "$RT" -maxdepth 1 \( -name 'System*.dll' -o -name 'Microsoft.*.dll' -o -name mscorlib.dll -o -name netstandard.dll \) ! -name '*Native*' ! -name 'Microsoft.DiaSym*' | sed 's/.*/-r:"&"/'
  for d in Dalamud Dalamud.Bindings.ImGui Lumina BCnEncoder CommunityToolkit.HighPerformance; do echo "-r:\"$HOOKS/$d.dll\""; done; cp "$HOOKS"/{BCnEncoder,CommunityToolkit.HighPerformance}.dll $OUT/
  ls Core/*.cs Plugin/*.cs; } > $OUT/build.rsp
MSYS_NO_PATHCONV=1 "$CSC" -noconfig @$OUT/build.rsp
cp ModMender.json $OUT/
