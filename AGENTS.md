# Agent instructions

These rules apply to any coding agent working in this repository.

- `SPEC.md` is the source of truth for scope and design. Update it when a deliberate design decision changes, and say why.
- Tests come first and use independent oracles: official specifications, RFCs, laws or manuals (cite them in a comment), another established implementation, or reasoning written in a comment. Never use this project's own output as an expected value.
- README and docs examples are executed by tests.
- Every security claim has an adversarial test; anything unproven is listed as a known limitation.
- Subprocesses always have a timeout and bounded captured output.
- Wall-clock performance assertions are opt-in through an environment variable and never part of the default test run.
- Only synthetic data. No real people's personal data in fixtures, docs or tests.
- Build, type check, lint and tests must be clean, with warnings treated as errors.
- Line endings are LF (`.gitattributes`). Code must work on Linux, Windows and macOS.
- Packages reach NuGet only through the release workflow (`.github/workflows/release.yml`) on a `v*` tag pushed by the owner (owner decision, 2026-12). Agents do not push packages, create tags or releases, or deploy.
- Do not add Dependabot or other bots that open pull requests.
- Do not use Docker.
