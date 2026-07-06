#!/usr/bin/env bash
set -euo pipefail

# Builds ReMass.dll against the game's managed assemblies.
#
# ReMass talks to PartId purely by reflection (see PartIdBridge.cs), so it does
# NOT need PartId.dll at compile time. It only needs the Spaceflight Simulator
# managed assemblies. Point MANAGED at your install if the default path differs.

ROOT="$(cd "$(dirname "$0")" && pwd)"
UNITY="/Applications/Unity/Unity-6000.1.17f1/Unity.app/Contents"
MONO="$UNITY/MonoBleedingEdge/bin/mono"
CSC_EXE="$UNITY/MonoBleedingEdge/lib/mono/4.5/csc.exe"
MANAGED="/Users/01/Library/Application Support/Steam/steamapps/common/Spaceflight Simulator/SpaceflightSimulatorGame.app/Contents/Resources/Data/Managed"
OUT="$ROOT/dist/ReMass.dll"

mkdir -p "$ROOT/dist"

"$MONO" "$CSC_EXE" \
  -target:library \
  -langversion:latest \
  -out:"$OUT" \
  -r:"$MANAGED/netstandard.dll" \
  -r:"$MANAGED/Assembly-CSharp.dll" \
  -r:"$MANAGED/UnityEngine.dll" \
  -r:"$MANAGED/UnityEngine.CoreModule.dll" \
  -r:"$MANAGED/UnityEngine.IMGUIModule.dll" \
  -r:"$MANAGED/UnityEngine.InputLegacyModule.dll" \
  -r:"$MANAGED/UnityEngine.TextRenderingModule.dll" \
  -r:"$MANAGED/UnityEngine.UI.dll" \
  -r:"$MANAGED/UnityEngine.UIModule.dll" \
  "$ROOT/Main.cs" \
  "$ROOT/AbsoluteMassWindow.cs" \
  "$ROOT/PartIdBridge.cs" \
  "$ROOT/MassPanelTouchBlocker.cs"

echo "$OUT"
