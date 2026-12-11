#!/bin/sh
# Uninstall SpireAdvisorPlus mod from Slay the Spire 2 on macOS.
# Removes ONLY <SlayTheSpire2.app>/Contents/MacOS/mods/SpireAdvisorPlus.
set -eu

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

TARGET_DIR="$APP_PATH/Contents/MacOS/mods/SpireAdvisorPlus"
if [ -e "$TARGET_DIR" ]; then
    rm -rf -- "$TARGET_DIR"
    echo "Removed $TARGET_DIR"
else
    echo "Not installed: $TARGET_DIR"
fi
