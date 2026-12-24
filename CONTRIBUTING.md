# Contributing to AniDōki

Thanks for helping out. This guide covers how the repository is laid out, how to build and test it, and what a pull request needs.

## Project layout

AniDōki targets .NET 10 and Jellyfin 12.4. The solution is `jellyfin-anidoki.sln`.

- `jellyfin-anidoki/`: the plugin, in one folder per feature. Each folder's namespace follows its path (`Trackers/Kitsu/` is `jellyfin_anidoki.Trackers.Kitsu`), except `Sync/`, which keeps the root `jellyfin_anidoki` namespace because of its `Sync` class.
  - `Trackers/`: the tracker contracts, and one folder per tracker (`AniList/`, `Kitsu/`, `Mal/` and so on) with its API calls, client and models.
  - `Auth/` (sign-in, callbacks and tracker tokens), `Settings/` (plugin and user settings, anime libraries, Plugin Pages), `AnimeIds/` (the anime list and ARM lookups) and `Common/` (small shared helpers).
  - `Sync/`, `Playback/`, `Matching/`, `Resolution/`, `Planning/`, `Execution/`, `Preview/`, `Progress/`, `ManualMarks/`, `Notifications/`, `Operations/`, `Storage/` and `Logging/`: the sync pipeline and the features built on it.
- `jellyfin-anidoki/Web/`: the embedded HTML, JavaScript, CSS and images for the plugin pages, the popup and the notifications. When you add a file, register it as an `EmbeddedResource` in `jellyfin-anidoki.csproj`; it is served as `jellyfin_anidoki.Web.<file>`.
- `jellyfin-anidoki-unit-tests/`: NUnit tests, in folders that mirror the plugin's.
- `scripts/`: release tooling (`release.py`) and its Python and Node tests.
- `.github/workflows/`: CI, releases and the optional Docker image.
- `docs/releasing.md`: how releases are tagged and published.

## Build and test

You need the .NET 10 SDK, Python 3, git and Node 24 (for the UI tests). Run everything from the repository root:

```sh
dotnet restore jellyfin-anidoki.sln
dotnet build jellyfin-anidoki.sln --configuration Release --no-restore
dotnet test jellyfin-anidoki-unit-tests/jellyfin-anidoki-unit-tests.csproj --configuration Release --no-build
python3 scripts/release.py check
python3 -m unittest discover -s scripts/tests -v
node --test scripts/tests/ui/*.test.mjs
```

Rebuild before using `--no-build`. CI runs the same checks on every pull request.

To try a change in Jellyfin, build an installable folder and copy its three files into `plugins/anidoki`, then restart Jellyfin:

```sh
python3 scripts/release.py local
```

The build is versioned from the latest release tag (for example `1.1.1.27`), so logs and bug reports show which commit you are running.

## Coding style

- `.editorconfig` defines the whitespace rules: four-space indents, opening braces on the same line, and LF line endings. Run `dotnet format whitespace jellyfin-anidoki.sln` before pushing. CI fails if it would change anything.
- Prefer file-scoped namespaces in new files.
- Use PascalCase for types and methods, camelCase for locals, and `_camelCase` for private fields.
- Keep one statement per line in new code.
- Nullable reference types are on in the plugin and the tests, and every compiler and analyzer warning fails the build, nullable ones included. No file opts out with `#nullable disable`. Fix a nullable error with an annotation or a real null check, not with `#pragma` or a `!` that hides a value that can be null.
- Logging:
  - Use message templates (`_logger.LogInformation("({Provider}) Updated \"{Title}\" to {Change}", provider, title, change)`), never string interpolation.
  - Say what happened in a few plain words, starting with the verb: `Did not send "FLCL": toast was seen`. No closing punctuation or `...`, and no "you" or "your". A reason follows a colon.
  - Put titles in quotes (`\"{ItemName}\"`, `\"{SeriesName}\"`, `\"{Title}\"`), and nothing else but the names of settings, tasks and files.
  - Information is one line per outcome and Debug is for steps. Warning is a failure the plugin carried on from or something the admin should act on. Error is an unexpected failure, and passes the exception as the first argument.
  - The log file puts a label such as `[Playback 2cf8caf9]`, `[Sync 14d15dc7]` or `[Discord]` before each line. It comes from the running operation, from `logger.Label(...)`, from `[LogLabel("Popup")]` on a controller, or from the class (`Logging/LogLabel.cs`); give a new class its label there. A line about one tracker then starts with `({Provider}) `. Write no other prefix into a message.
  - Reuse the property names already in the code (`{UserId}`, `{ItemName}`, `{SeriesName}`, `{SeasonNumber}`, `{EpisodeNumber}`, `{Title}`, `{Count}`, `{Reason}`, and `{Duration}` for how long a step took, from `LogText.Since`). Positions, durations and counted nouns come from `LogText`, and IDs of users from `LogLabel.Short`.
  - Lines written during a sync already carry the operation's ID, kind and user through a logging scope, so only the line that starts one repeats them in full.
  - One line per event. Only a playback's stop and a tracker's JSON answer continue below their line, as stacked JSON.
  - Response bodies go to Debug only, through `LogText.Body`. `python3 -m unittest discover -s scripts/tests` checks these rules.
- Comments explain why the code works the way it does. History belongs in commit messages.

## Tests

- Use NUnit, Moq and Moq.Contrib.HttpClient. HTTP calls use deterministic fixtures, never live tracker APIs.
- Name suites `*Tests` and give tests descriptive names.
- Changes to synchronization, provider status or episode resolution need a regression test.
- Python tests use `unittest` with `test_*` names.

## Pull requests

- Branch from `development`, name the branch after the change's type (`feat/`, `fix/`, `docs/`, `test/` or `chore/<topic>`), and target `development`. Write the PR title as a plain sentence for the changelog, without a `feat:`-style prefix. The PR policy check enforces the branch name, the title and a changelog label.
- Write commit subjects in the imperative. History uses `feat:`, `fix:`, `test:` and `chore:` prefixes.
- **PR titles become changelog entries**, so make them descriptive for users. Label the PR `enhancement`, `bug` or `documentation` so the changelog groups it, and add `breaking` if users must act on the change (see the versioning policy in [docs/releasing.md](docs/releasing.md)).
- In the description, explain the behaviour change, link any issue, and say how you validated it. Include screenshots for UI changes.
- The **Build and test** check must pass before merging.

## Security

Never commit credentials, tokens or webhook URLs, and keep them out of logs. Report vulnerabilities privately to the maintainer rather than in a public issue.

## Releases

Maintainers release by tagging `development`; the tag is the only place a version is set. The project and `build.yaml` stay at the `0.0.0.0` placeholder, so don't bump them in a PR. See [docs/releasing.md](docs/releasing.md) for how the version is chosen and published.
