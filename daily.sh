#!/bin/bash
cd "$(dirname "$0")" || exit 1
for pause in 0 120 600; do
    sleep "$pause"
    echo "== $(date '+%Y-%m-%d %H:%M:%S')"
    dotnet run publish.cs -- --publish "$@" 2>&1 && exit 0
done
osascript -e 'display notification "Η σημερινή δημοσίευση δεν ολοκληρώθηκε. Δες το ~/Library/Logs/smarterbywords.log" with title "Smarter by Words"'
exit 1
