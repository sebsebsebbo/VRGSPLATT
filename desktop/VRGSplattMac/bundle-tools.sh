#!/bin/sh
# Xcode build phase: puts the programs SCAN training and PULL need into the app (Contents/Helpers), signed:
#   vrgsplatt  - the desktop pipeline tool (../VRGSplatt, not in the public repo), built self-contained for macOS
#   brush_app  - Brush (Apache-2.0), from vendor/brush (see "Bundled tools" in README.md)
# Each is optional: without its source the app builds without it, and the app says so when it is needed.
# Helpers are signed in a staging folder and copied only when they changed; if anything changed the app is re-sealed,
# so quick rebuilds (where Xcode may skip its own signing step) keep a valid signature.
set -e
HELPERS="$TARGET_BUILD_DIR/$CONTENTS_FOLDER_PATH/Helpers"
LICENSES="$TARGET_BUILD_DIR/$UNLOCALIZED_RESOURCES_FOLDER_PATH/licenses"
STAGE="$DERIVED_FILE_DIR/helpers"
mkdir -p "$HELPERS" "$LICENSES" "$STAGE"
SIGN="${EXPANDED_CODE_SIGN_IDENTITY:--}"
CHANGED=0
# a real certificate (Developer ID, for notarising) needs Apple's secure timestamp; ad-hoc signing can't have one
TS="--timestamp=none"; [ "$SIGN" != "-" ] && TS="--timestamp"
sign_vrgsplatt() { codesign --force --sign "$SIGN" --options runtime $TS --entitlements "$SRCROOT/VRGSplattMac/Helper.entitlements" "$STAGE/vrgsplatt"; }
sign_brush() { codesign --force --sign "$SIGN" --options runtime $TS "$STAGE/brush_app"; }
# staged helpers signed with another identity (e.g. ad-hoc, before switching to Developer ID) are signed again
if [ "$(cat "$STAGE/.identity" 2>/dev/null)" != "$SIGN" ]; then
    [ -x "$STAGE/vrgsplatt" ] && sign_vrgsplatt
    [ -x "$STAGE/brush_app" ] && sign_brush
    echo "$SIGN" > "$STAGE/.identity"
fi

place() {   # place <staged file> <name>
    if ! cmp -s "$1" "$HELPERS/$2"; then cp "$1" "$HELPERS/$2"; CHANGED=1; fi
}

# ---- vrgsplatt
TOOL="$SRCROOT/../VRGSplatt"
DOTNET=""
for d in /usr/local/share/dotnet/dotnet /opt/homebrew/bin/dotnet "$HOME/.dotnet/dotnet"; do [ -x "$d" ] && DOTNET="$d" && break; done
if [ -f "$TOOL/VRGSplatt.csproj" ] && [ -n "$DOTNET" ]; then
    OUT="$DERIVED_FILE_DIR/vrgsplatt-publish"
    if [ ! -x "$STAGE/vrgsplatt" ] || [ -n "$(find "$TOOL" \( -name '*.cs' -o -name '*.csproj' \) -newer "$STAGE/vrgsplatt" | head -1)" ]; then
        # a clean environment: MSBuild reads environment variables as properties, and Xcode's (TARGETNAME, …) break the build
        env -i HOME="$HOME" PATH="/usr/bin:/bin:/usr/sbin:/sbin" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 \
            "$DOTNET" publish "$TOOL/VRGSplatt.csproj" -c Release -r osx-arm64 --self-contained \
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none \
            -o "$OUT" --nologo -v quiet
        cp "$OUT/vrgsplatt" "$STAGE/vrgsplatt"
        sign_vrgsplatt
    fi
    place "$STAGE/vrgsplatt" vrgsplatt
    lic() { [ -f "$1" ] && { cmp -s "$1" "$LICENSES/$2" || { cp "$1" "$LICENSES/$2"; CHANGED=1; }; }; return 0; }
    lic "$(dirname "$DOTNET")/LICENSE.txt" dotnet-LICENSE.txt
    lic "$(dirname "$DOTNET")/ThirdPartyNotices.txt" dotnet-ThirdPartyNotices.txt
    lic "$(ls "$HOME"/.nuget/packages/skiasharp/*/LICENSE.txt 2>/dev/null | tail -1)" SkiaSharp-LICENSE.txt
    lic "$SRCROOT/vendor/brush/LICENSE" Apache-2.0.txt
    lic "$SRCROOT/licenses/vrgsplatt-components.txt" README.txt
else
    echo "warning: vrgsplatt not bundled (needs desktop/VRGSplatt and the .NET SDK): SCAN training and PULL will be unavailable"
fi

# ---- Brush
BRUSH="$SRCROOT/vendor/brush"
if [ -x "$BRUSH/brush_app" ]; then
    if [ ! -x "$STAGE/brush_app" ] || [ "$BRUSH/brush_app" -nt "$STAGE/brush_app" ]; then
        cp "$BRUSH/brush_app" "$STAGE/brush_app"
        sign_brush
    fi
    place "$STAGE/brush_app" brush_app
    cmp -s "$BRUSH/LICENSE" "$LICENSES/Brush-LICENSE.txt" || { cp "$BRUSH/LICENSE" "$LICENSES/Brush-LICENSE.txt"; CHANGED=1; }
else
    echo "warning: Brush not bundled (vendor/brush/brush_app missing): SCAN training will look for BRUSH_PATH"
fi

# Re-seal only an app Xcode has already signed (a quick rebuild); in a full build Xcode signs it after this step.
APP="$TARGET_BUILD_DIR/$WRAPPER_NAME"
if [ "$CHANGED" = 1 ] && [ -f "$APP/Contents/_CodeSignature/CodeResources" ]; then
    ENT="$TARGET_TEMP_DIR/$WRAPPER_NAME.xcent"; [ -f "$ENT" ] || ENT="$SRCROOT/$CODE_SIGN_ENTITLEMENTS"
    OPTS=""; codesign -dv "$APP" 2>&1 | grep -q "runtime" && OPTS="--options runtime"
    codesign --force --sign "$SIGN" $OPTS --entitlements "$ENT" $TS --generate-entitlement-der "$APP"
fi
