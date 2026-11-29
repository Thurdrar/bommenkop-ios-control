#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."
command -v xcodebuild >/dev/null || { echo 'Xcode on macOS is required.' >&2; exit 1; }
command -v xcodegen >/dev/null || { echo 'Install XcodeGen from Homebrew first: brew install xcodegen' >&2; exit 1; }

swift test --package-path BommenkopCore
swift Build/create-icon.swift
xcodegen generate --spec project.yml

artifacts="$PWD/Build/artifacts"
mkdir -p "$artifacts"
cp BommenkopControl/Assets.xcassets/AppIcon.appiconset/AppIcon.png "$artifacts/AppIcon.png"
xcodebuild -project BommenkopControl.xcodeproj -scheme BommenkopControl \
  -configuration Release -destination 'generic/platform=iOS' \
  -archivePath "$artifacts/BommenkopControl.xcarchive" \
  archive CODE_SIGNING_ALLOWED=NO CODE_SIGNING_REQUIRED=NO

app="$artifacts/BommenkopControl.xcarchive/Products/Applications/BommenkopControl.app"
test -d "$app"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT
mkdir -p "$stage/Payload"
ditto "$app" "$stage/Payload/BommenkopControl.app"
(cd "$stage" && /usr/bin/zip -qry "$artifacts/Bommenkop-Control-2.0.0-unsigned.ipa" Payload)
python3 Build/verify-ipa.py "$artifacts/Bommenkop-Control-2.0.0-unsigned.ipa"
shasum -a 256 "$artifacts/Bommenkop-Control-2.0.0-unsigned.ipa" > "$artifacts/SHA256SUMS.txt"
cat > "$artifacts/INSTALLATION.txt" <<'NOTICE'
Bommenkop Control 2.0.0 — native iPhone app (iOS 16+).
This IPA is UNSIGNED. It must be signed for your iPhone before installation.
It cannot be installed by tapping Trust alone.
No website password, API key, private signing material or source project is included.
Use your existing personal Apple signing/sideloading workflow, or sign/export from
Xcode using your own Apple development team and registered device.
NOTICE
echo 'Native device archive and unsigned IPA built. Signing remains required.'
