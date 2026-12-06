# MelodyBrain

Agent instructions for this repository. The public entry point is `README.md`; architecture and API details are in `docs/`.

## Layout

- `server/` is the .NET 8 API (`MelodyBrain.Api`) plus its xUnit tests.
- `trainer/` is the Python pipeline that builds the model bundles.
- `site/` is the static public site.
- `private/` holds local-only notes and is excluded from git.

Music database facts come from the real Lite bundle in `trainer/build/beta/lite`. The server reads `bundle_meta.json` and `brain.sqlite`; it never invents tracks.

## Live Full-Stack E2E Testing (Pre-Release, Local Only)

The full real-stack suite is `./scripts/run-live-e2e.sh`. It delegates to the sibling MelodyBridge checkout and boots three real local servers (Jellyfin from the official generic Linux amd64 tarball, MelodyBridge, and MelodyBrain with the real Lite 1M bundle), downloads real audio through MelodyBridge's own plugins, and drives the real Jellyfin and MelodyBrain APIs. Run it locally before cutting any beta or stable release of MelodyBrain or MelodyBridge. Never add it to GitHub Actions.

### Zero-Faking Policy (applies to every future session)

- Never replace real Jellyfin, real MelodyBridge, real MelodyBrain, the real Lite 1M model, or real music downloads with mocks, stubs, synthetic tracks, or pre-seeded audio files.
- Never bypass, loosen, or delete an E2E assertion to hide a failure.
- When a live E2E test fails, diagnose and fix the real application code, add a unit or integration regression test where it helps, and rerun the full live suite until every scenario passes honestly.
- Keep `.e2e-cache/` strictly gitignored. Only the test code and the runner scripts are committed.

## Verify before committing

```bash
dotnet build server/MelodyBrain.sln -c Release
dotnet test server/MelodyBrain.sln -c Release --no-build
cd trainer && uv run ruff check . && uv run pytest
```
