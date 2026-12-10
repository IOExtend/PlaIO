# AGENTS.md

## Scope and workflow

- Read [CONTRIBUTING.md](CONTRIBUTING.md), [README.md](README.md) and the relevant pages under `docs/` before editing. Check open issues and pull requests to avoid duplicate work. Discuss larger changes in an issue first; keep each change focused.
- `src/PlaIO` is the pure managed read-only engine for Archicad PLA/PLN and the BIMx cover. Keep non-public implementation details in `PlaIO.Internal`. `src/PlaIO.Cli` provides command-line reporting; `src/PlaIO.Scene` is the adapter to IOScene, not a dependency of the engine. Tests live under `tests/`.
- Preserve the existing public API, CLI output and read-only behavior unless an intentional change is agreed. Keep unsupported or uncertain fields raw and document what is actually verified. Do not claim complete geometry or BIMx content support. Follow the surrounding style, nullable annotations and warnings-as-errors; document public APIs with XML comments. Library code must not write to the console.

## Clean-room and privacy

- Implement independently from documented formats and authorized interoperability samples. Never incorporate vendor code, SDK internals, headers, binaries, or material derived from vendor binaries. See `CONTRIBUTING.md` and `SECURITY.md`.
- Use synthetic fixtures. Private test inputs remain outside version control; do not include confidential models, names, paths, sizes, GUIDs, or other sample details in commits, tests, logs, issues or PRs. Use GitHub noreply commit email. Report security concerns privately through the repository Security tab.

## Build and validation

Use the SDK selected by `global.json` and the .NET 8 runtime. From the repository root, matching CI:

```sh
dotnet restore PlaIO.slnx
dotnet build PlaIO.slnx -c Release --no-restore
dotnet test PlaIO.slnx -c Release --no-build
```

- Run applicable tests on both target frameworks (.NET 8 and 10). CI covers Windows, Linux and macOS; state which platforms you actually tested. Add regression tests for behavior changes using synthetic inputs.
- Private fixture tests may skip without `PLAIO_TEST_FILES` or `PLAIO_TEST_VECTORS` (see `docs/test-fixtures.md`); report skips honestly.
- For reader changes, compare before/after `plaio info`, `plaio blocks` and `plaio directory --out <file.json>` on the same permitted inputs, plus affected exports. Keep outputs outside the repository and explain intended changes without private details.
- Review the final diff for scope and unintended changes. In the PR, record the problem, solution, commands and results, skips, and output comparisons where applicable. Do not merge, tag, release or publish packages without separate maintainer approval.
