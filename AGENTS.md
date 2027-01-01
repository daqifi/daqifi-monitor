# Contribute to DAQiFi Monitor

Read the [intent](docs/intent.md) and the [evidence](docs/evidence.md). Use [GitHub Issues](https://github.com/daqifi/daqifi-monitor/issues) for priorities, dependencies and progress. Link the issue in your pull request.

## Change one behavior at a time

1. Check the affected slice in [model.em](model/model.em). Add a slice when the workflow changes.
2. Put the rules and failure scenarios in its [slice document](model/slices/). Give each invariant a stable ID. Record unresolved decisions before implementation.
3. Wait until a person has approved the slice. A `draft` slice is a proposal. Never change its status for the reviewer. The first version was written before its slices, so its code exists while they are drafts.
4. Write a failing acceptance test. Start its name (`DisplayName` in C#) with the invariants that it checks. Test the behavior through the page or the engine, with the simulated board behind it.
5. Implement the smallest change that passes the test. Update the simulated board with the same change. Check its assumptions against the firmware source and recorded replies of a board.
6. Record which checks ran. Keep proposals, simulated results and results from a real board distinct. Only record a review or a bench test that occurred.

Use the current slice document as the specification. Generate diagrams from the model. Keep design decisions beside the behavior they affect.

## Work with a board

Default to the simulated board. Keep CI offline from the bench. Ask the owner of the board before a physical run.
Never delete a file from an SD card, write over one or format a card.
Keep serial numbers out of commits, screenshots, issues and pull requests.

## Review prose

Use [Humanizer](.agents/skills/humanizer/SKILL.md) for all text people read, including messages on the page, issues and pull requests. Apply the [technical writing skill](.agents/skills/technical-writing/SKILL.md). Verify the facts again after editing.

The vendored Humanizer skill and its license come from [blader/humanizer at a7d8ee0](https://github.com/blader/humanizer/tree/a7d8ee075f06e624024beac0d4485b179a5e16ab). Update both files together.

## Run the checks

Use the .NET 10 SDK, Node.js 24 and the version of [em](https://github.com/milehimikey/em) in `.em-version`.

```sh
dotnet test
npm ci --prefix tests/page && npm test --prefix tests/page
em_cli() { npx --yes "@milehimikey/em@$(cat .em-version)" "$@"; }
em_cli validate model/model.em --strict
em_cli render model/model.em -o model/model.svg
em_cli coverage model/model.em --tests tests --include-ready --strict
.github/check-citations.sh
```

The SVG is for your own look and stays out of Git. After each merge GitHub draws it again, on the branch [model-picture](https://github.com/daqifi/daqifi-monitor/blob/model-picture/model.svg).
The page tests use the Chrome of your computer. Set `CHROME` to the path of another one.
`em coverage` checks approved slices only. `check-citations.sh` checks that a test cites each invariant, also in a draft.
