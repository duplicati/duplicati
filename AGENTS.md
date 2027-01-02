# Instructions for coding agents

Duplicati is a backup client that stores encrypted, deduplicated, incremental backups on cloud storage and file servers. It is written in C# on .NET 10 and runs on Windows, macOS and Linux.

This file is the single source of instructions for coding agents. `CLAUDE.md`, `GEMINI.md` and `.github/copilot-instructions.md` only point here, so edit this file and leave those alone.

## Repository layout

| Path                                                  | Contents                                                                                                                                                |
| ----------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Duplicati.slnx`                                      | The solution with all projects, including the tests                                                                                                     |
| `Duplicati/Library/Main`                              | The backup engine: `Controller`, `Options`, the handlers in `Operation/`, the local database in `Database/`, the volume formats in `Volumes/`           |
| `Duplicati/Library/Backend/*`                         | One project per storage destination (S3, SSH, WebDAV, ...)                                                                                              |
| `Duplicati/Library/Backends`, `SourceProviders`       | The lists that register the built-in backends and source providers                                                                                      |
| `Duplicati/Library/Interface`                         | The interfaces that backends, modules and source providers implement                                                                                    |
| `Duplicati/Library/*`                                 | Shared libraries: `Utility`, `Common`, `Encryption`, `Compression`, `Snapshots`, `Logging`, `SQLiteHelper`, `Modules`, `SecretProvider`, `RestAPI`, ... |
| `Duplicati/Server`, `Duplicati/WebserverCore`         | The server process and its REST API                                                                                                                     |
| `Duplicati/CommandLine/*`                             | The command line tools (`CLI`, `DatabaseTool`, `RecoveryTool`, `ServerUtil`, ...)                                                                       |
| `Duplicati/Agent`, `GUI`, `Service`, `WindowsService` | The remotely managed agent, the tray icon and the service wrappers                                                                                      |
| `Executables/*`                                       | Thin projects that produce the shipped binaries. Run and publish from here                                                                              |
| `Duplicati/UnitTest`                                  | All NUnit tests, unit and integration                                                                                                                   |
| `LiveTests`                                           | Backend tests that need real credentials. They run in CI only                                                                                           |
| `playwright-tests`                                    | Browser tests against a running server                                                                                                                  |
| `shell-tests`                                         | Bats tests of the install scripts                                                                                                                       |
| `ReleaseBuilder`                                      | Builds the installers and packages, see `ReleaseBuilder/README.md`                                                                                      |
| `proprietary/`                                        | Source under the Duplicati Inc license, not MIT. See [Licenses](#licenses)                                                                              |
| `Localizations`                                       | Translation files, managed through Transifex                                                                                                            |
| `skills/`                                             | Agent skills for Duplicati users, mirrored to `duplicati/agent-skills`                                                                                  |
| `thirdparty/`, `Tools/`, `BuildTools/`                | Vendored code, helper tools and build scripts                                                                                                           |

The web UI is not in this repository. `Duplicati/Server/webroot/ngclient` only pins a version of the package built from [duplicati/ngclient](https://github.com/duplicati/ngclient). `Duplicati/Server/webroot/ngax` is the older AngularJS UI, which is still shipped and is edited here.

## Build, run and test

```bash
dotnet restore Duplicati.slnx
dotnet build --no-restore Duplicati.slnx
```

Build a single project while iterating; the whole solution is slow. Read the end of the output for `Build succeeded` instead of trusting the exit code of a piped command.

Run the server or the command line client from `Executables`:

```bash
dotnet run --project Executables/Duplicati.Server -- --webservice-password=easy1234
dotnet run --project Executables/Duplicati.CommandLine -- help
```

### Tests

The tests use NUnit and are grouped with `[Category("...")]`. CI runs two sets, on Linux, Windows and macOS:

```bash
# Unit tests
dotnet test --no-build --filter "TestCategory!=Integration&TestCategory!=DiskImageLocal&TestCategory!=ExcludedFromCLI&TestCategory!=PrometheusContainer&FullyQualifiedName!~SecretProviderSetSecretTests" Duplicati.slnx

# Integration tests
dotnet test --no-build --filter "TestCategory=Integration" Duplicati.slnx
```

Both take a long time. While working, run only the tests that cover the change:

```bash
dotnet test Duplicati/UnitTest/Duplicati.UnitTest.csproj --filter "FullyQualifiedName~RepairHandlerTests"
```

- Filter on `TestCategory`, not `Category`. Both select the same tests, but the NUnit adapter drops a filter without a `TestCategory` clause when it selects more than 2000 tests, and then runs every test in the assembly and hides the results of the excluded ones. `ClassName` is not a property of NUnit tests; use `FullyQualifiedName`.
- Set `DUPLICATI__AES_V3_ITERATIONS=10000` as CI does, or every encrypted volume costs a full key derivation.
- Tests that run backups inherit `BasicSetupHelper`, which gives them source, destination and restore folders under `duplicati_testdata` (override with `UNITTEST_BASEFOLDER`).
- Tests in the `IPC` category start `Executables/Duplicati.CommandLine/bin/Debug/net10.0/Duplicati.CommandLine` as a separate process. Rebuild that project after changing the engine, or the tests run the old code.
- A bug fix comes with a test that fails without the fix. New test classes go in `Duplicati/UnitTest` with a fitting category.
- The Playwright tests need a server on port 8200 with the password `easy1234`; see the `playwright_tests` job in `.github/workflows/tests.yml` for the exact steps.
- `npm run lint:style` checks the ngax stylesheets.

## Code conventions

- Follow `.editorconfig`: UTF-8, LF line endings, four spaces for C#, two for JSON, YAML, XML and web files. A few older files have other line endings. Keep whatever the file has, and check `git diff --stat` after a scripted rewrite so a small edit does not touch every line.
- Every C# file starts with the license header: MIT in the core, the header used by the neighbouring files in `proprietary/`. Copy it from a file in the same folder.
- Nullable reference types are on. Do not silence warnings with `!` where a check is possible.
- Do not give parameters default values. Make the parameter required and update every caller.
- Public and internal members have XML doc comments. Comments explain why, not what.
- Text shown to users goes through `LC.L(...)` in the `Strings.cs` of its project, so it can be translated. Do not build sentences by joining translated fragments.
- Do not edit the `.po` and `.mo` files in `Localizations`. Translations are made in Transifex.
- Log with `Duplicati.Library.Logging.Log` and a `LOGTAG` for the class. Each message has an id that users filter on, so do not change existing ids.
- Database commands in `Duplicati.Library.Main` use the extension methods that take `writeLog`. The plain `ExecuteReaderAsync`, `ExecuteNonQueryAsync` and `ExecuteScalarAsync` are banned by `BannedSymbols.txt` and fail the build.
- The code runs on three operating systems. Use `Path.Combine` and the helpers in `Duplicati.Library.Common.IO` for paths, and guard platform calls with `OperatingSystem.IsWindows()` and its siblings.
- Avoid new NuGet packages when the framework can do the job.

## Compatibility

Backups outlive the version that made them, and users move between versions. Treat these as fixed interfaces:

- **The remote volume format and file names.** A change must still read everything an older version wrote.
- **Option names and their meaning.** Add an option instead of changing one. To retire one, mark it deprecated and keep it working.
- **The REST API.** The web UI is also hosted on its own for remote access, so a new UI talks to older servers. Extend the API; do not change or remove what exists.
- **The database schemas.** See below.

### Changing a database schema

There are three SQLite schemas, each in a `Database schema` folder: the local backup database (`Duplicati/Library/Main/Database/Local`), the sync database (`Duplicati/Library/Main/Database/Sync`) and the server database (`Duplicati/Library/RestAPI/Database`). A new version N needs all of:

1. An upgrade script `Database schema/N. <name>.sql`. Do not update the `Version` table in it; the upgrader does that.
2. The same change in `Schema.sql`, with the version on its last line raised to N.
3. A downgrade script `Database schema/Downgrade/N. <name>.sql`. It is stored in the database and run by older releases, so it is plain SQL: no `{#if}` blocks and no use of the `Version` or `SchemaScript` tables.
4. The expected version constants in `Duplicati/UnitTest/DatabaseUpgraderTests.cs`.

## Adding a backend

Create a project in `Duplicati/Library/Backend/<Name>` that implements `IBackend` (and `IStreamingBackend` where it can), with its texts in `Strings.cs`. Register it in `Duplicati/Library/Backends/BackendModules.cs`, add the project to `Duplicati.slnx`, and add tests. Use an existing backend of the same kind (object storage, file protocol, OAuth service) as the template.

## Licenses

The core is MIT licensed. Everything in `proprietary/` is under the Duplicati Inc Software license in `proprietary/LICENSE`. Core projects do not reference proprietary projects except through the loaders that already exist, and code is not moved or copied between the two. Proprietary code can be modified if needed, either to fix issues or if an interface changes.

## Working in this repository

- Branches are named `fix/...`, `feature/...`, `chore/...` or `test/...`, and pull requests target `master`.
- Commit subjects are one short sentence in the imperative that says what changes for the user, such as "Keep databases that are in use when cleaning up with the DatabaseTool".
- Do not edit `changelog.txt`; it is written when a release is made.
- Never put real credentials, backup passphrases or access tokens in code, tests or logs.
- Plan and analysis documents do not belong in the repository unless asked for.
