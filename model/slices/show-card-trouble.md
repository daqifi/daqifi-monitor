---
schemaVersion: 1
pattern: state-view
swimlane: Recording → Owner
status: draft
version: 1
---

# Show what happened to the card

Answer two questions: is the data safe, and where does it go now?

## Invariants

- INV-080 — During a card trouble, show since when, what happened, where the samples go and when the card gets its next try. Mark each recording as complete, with gaps, not known or not checked yet.

## Scenarios

| Given | When | Then |
| --- | --- | --- |
| The samples come straight to the computer over USB | The owner opens the page | Say so, with the reason and the time of the next try. |
| A recording just arrived | The check is not done | Do not call it complete. |
