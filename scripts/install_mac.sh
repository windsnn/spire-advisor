#!/bin/sh
# Install SpireAdvisorPlus mod into Slay the Spire 2 on macOS (manual local install).
# Only creates/replaces <SlayTheSpire2.app>/Contents/MacOS/mods/SpireAdvisorPlus,
# preserving any existing SpireAdvisor.config.json and models/ directory, and never touching other mods.
set -eu

SCRIPT_DIR=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
REPO_DIR=$(CDPATH= cd -- "$SCRIPT_DIR/.." && pwd)
SRC_MOD="$REPO_DIR/dist/SpireAdvisorPlus"
GAME_VERSION="v0.115.0"
DEFAULT_APP="$HOME/Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app"
APP_PATH="${STS2_APP:-$DEFAULT_APP}"

while [ $# -gt 0 ]; do
    case "$1" in
        --app) APP_PATH="$2"; shift 2 ;;
        -h|--help)
            echo "Usage: $0 [--app /path/to/SlayTheSpire2.app] [/path/to/SlayTheSpire2.app]"
            exit 0
            ;;
        -*)
            echo "Unknown option: $1" >&2
            exit 2
            ;;
        *)
            APP_PATH="$1"; shift 1
            ;;
    esac
done

# Validate staged build output BEFORE touching or deleting the target mod directory.
if [ ! -d "$SRC_MOD" ] || [ ! -f "$SRC_MOD/SpireAdvisorPlus.dll" ] || [ ! -f "$SRC_MOD/SpireAdvisorPlus.json" ]; then
    echo "Error: mod build output missing at $SRC_MOD (run scripts/build_mod.ps1 or dotnet build first)" >&2
    exit 1
fi

if [ ! -d "$APP_PATH/Contents/MacOS" ]; then
    echo "Error: not a SlayTheSpire2.app bundle (missing Contents/MacOS): $APP_PATH" >&2
    exit 1
fi

RELEASE_INFO="$APP_PATH/Contents/Resources/release_info.json"
if [ ! -f "$RELEASE_INFO" ]; then
    echo "Error: missing $RELEASE_INFO; cannot verify game version $GAME_VERSION" >&2
    exit 1
fi

if ! grep -Eq '"version"[[:space:]]*:[[:space:]]*"v0\.115\.0"' "$RELEASE_INFO"; then
    echo "Error: game version mismatch in $RELEASE_INFO (expected $GAME_VERSION)" >&2
    exit 1
fi

MODS_DIR="$APP_PATH/Contents/MacOS/mods"
TARGET_DIR="$MODS_DIR/SpireAdvisorPlus"
CFG_PATH="$TARGET_DIR/SpireAdvisor.config.json"
MODELS_PATH="$TARGET_DIR/models"

SAVED_CFG=""
MODELS_BACKUP=""
cleanup() {
    if [ -n "$SAVED_CFG" ] && [ -f "$SAVED_CFG" ]; then
        rm -f -- "$SAVED_CFG"
    fi
    if [ -n "$MODELS_BACKUP" ] && [ -d "$MODELS_BACKUP" ]; then
        mkdir -p -- "$TARGET_DIR"
        rm -rf -- "$MODELS_PATH"
        mv -- "$MODELS_BACKUP" "$MODELS_PATH" && echo "Restored preserved models folder -> $MODELS_PATH"
    fi
}
trap cleanup EXIT

if [ -f "$CFG_PATH" ]; then
    SAVED_CFG=$(mktemp)
    cp -p -- "$CFG_PATH" "$SAVED_CFG"
fi

mkdir -p -- "$MODS_DIR"
if [ -d "$MODELS_PATH" ]; then
    MODELS_BACKUP="$MODS_DIR/.SpireAdvisorPlus_models_backup_$$"
    rm -rf -- "$MODELS_BACKUP"
    mv -- "$MODELS_PATH" "$MODELS_BACKUP"
fi

rm -rf -- "$TARGET_DIR"
mkdir -p -- "$TARGET_DIR"
cp -R -- "$SRC_MOD/." "$TARGET_DIR/"

if [ -n "$MODELS_BACKUP" ] && [ -d "$MODELS_BACKUP" ]; then
    rm -rf -- "$MODELS_PATH"
    mv -- "$MODELS_BACKUP" "$MODELS_PATH"
    MODELS_BACKUP=""
    echo "Preserved existing $MODELS_PATH"
fi

if [ -n "$SAVED_CFG" ] && [ -f "$SAVED_CFG" ]; then
    cp -p -- "$SAVED_CFG" "$CFG_PATH"
    echo "Preserved existing $CFG_PATH"
fi

echo "Installed SpireAdvisorPlus ($GAME_VERSION) into: $TARGET_DIR"
