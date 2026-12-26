#!/bin/bash
# Sets the version number everywhere it's written.
#   ./version.sh 2.7.0            set it
#   ./version.sh --check 2.7.0    only check that every place says 2.7.0
#   ./version.sh --check          only check that every place says the same
set -euo pipefail
cd "$(dirname "$0")"
CHECK=""; [ "${1:-}" = --check ] && { CHECK=1; shift; }
VERSION="${1:-}"
[ -n "$CHECK" ] && [ -z "$VERSION" ] && VERSION="$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' windows/Rewind.csproj | tr -d '\r')"
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "Usage: ./version.sh X.Y.Z, or ./version.sh --check [X.Y.Z]" >&2; exit 1; }

# file | pattern: what's before the number and what's after it
PLACES=(
  'Resources/Info.plist|(<key>CFBundleShortVersionString</key>\s*<string>)[\d.]+(</string>)'
  'windows/Rewind.csproj|(<Version>)[\d.]+(</Version>)'
  'README.md|(\./release\.sh )[\d.]+( )'
  'windows/README.md|(\.\\release\.ps1 )[\d.]+( )'
  'windows/release.ps1|(Usage: \.\\release\.ps1 )[\d.]+(\s)'
)
BAD=0
for place in "${PLACES[@]}"; do
  file="${place%%|*}"
  # :raw keeps each file's own line endings.
  if CHECK="$CHECK" VERSION="$VERSION" PATTERN="${place#*|}" perl -e '
      my $f = shift; my $p = $ENV{PATTERN};
      open(my $in, "<:raw", $f) or die "$f: $!\n"; local $/; my $s = <$in>; close $in;
      my $before = $s;
      (my $n = ($s =~ s/$p/$1$ENV{VERSION}$2/g)) or die "$f: no version number found\n";
      exit 0 if $s eq $before;
      die "$f: not $ENV{VERSION}\n" if $ENV{CHECK};
      open(my $out, ">:raw", $f) or die "$f: $!\n"; print $out $s; close $out or die "$f: $!\n";
    ' "$file"; then :; else BAD=1; fi
done
# The apps show their version's part of the changelog after an update.
grep -q "^## ${VERSION//./\\.} (" CHANGELOG.md || { echo "CHANGELOG.md: no \"## $VERSION (date)\"" >&2; [ -z "$CHECK" ] || BAD=1; }
[ "$BAD" = 0 ] || exit 1
echo "version $VERSION in ${#PLACES[@]} files"
