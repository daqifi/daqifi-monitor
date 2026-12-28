#!/bin/sh
# Each invariant of a slice needs a test that cites it, and each citation needs its invariant.
cd "$(dirname "$0")/.." || exit 1
rules=$(grep -rhoE '^- INV-[0-9]+' model/slices | cut -c3- | sort)
double=$(echo "$rules" | uniq -d)
cited=$(grep -rhoE 'INV-[0-9]+' tests --include='*.cs' --include='*.test.mjs' | sort -u)
missing=$(for rule in $rules; do echo "$cited" | grep -qx "$rule" || echo "$rule"; done)
unknown=$(for rule in $cited; do echo "$rules" | grep -qx "$rule" || echo "$rule"; done)
[ -z "$double$missing$unknown" ] && exit 0
echo "Used twice:" $double
echo "Without a test:" $missing
echo "Only in a test:" $unknown
exit 1
