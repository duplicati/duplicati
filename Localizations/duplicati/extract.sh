#!/bin/bash
# gettext in PATH necessary
SCRIPT_DIR="$( cd "$( dirname "${BASH_SOURCE[0]}" )" && pwd )"
cd "$SCRIPT_DIR" || exit 1
cd ../../Duplicati/ || exit 1
# Only scan the files that call LC.L, as those are the only ones with strings to extract.
# The C# parser in xgettext does not understand newer syntax, such as raw string literals
# and @$"..." strings, and reports hundreds of bogus warnings for the remaining files.
find . -type f -name '*.cs' -exec grep -l 'LC\.L' {} + | sort > $SCRIPT_DIR"/"filelist_cs.txt

# Required to make sure we don't have \r\n in the extracted strings.
# Strip them in a temporary copy, so the source files keep their line endings
TMP_DIR=$(mktemp -d) || exit 1
trap 'rm -rf "$TMP_DIR"' EXIT
while IFS= read -r file; do
    mkdir -p "$TMP_DIR/$(dirname "$file")"
    tr -d "\r" < "$file" > "$TMP_DIR/$file"
done < $SCRIPT_DIR"/"filelist_cs.txt
cd "$TMP_DIR" || exit 1

xgettext -k --from-code=UTF-8 --output=$SCRIPT_DIR"/"localization.pot --files-from=$SCRIPT_DIR"/"filelist_cs.txt --language=C# --keyword=LC.L --no-check=url --no-check=email

# sed -i is broken on OSX
sed -e "s/charset=CHARSET/charset=UTF-8/g" $SCRIPT_DIR"/"localization.pot > $SCRIPT_DIR"/"localization.pot.tmp
mv $SCRIPT_DIR"/"localization.pot.tmp $SCRIPT_DIR"/"localization.pot
rm $SCRIPT_DIR"/"filelist_cs.txt
