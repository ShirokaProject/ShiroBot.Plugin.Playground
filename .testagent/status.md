# Verification status

## Acceptance mapping

| Requirement | Evidence |
| --- | --- |
| Playground only depends on the SDK | `ServiceContractChecks.RunAsync` / `NeutralServiceContract`: final assembly references contain no AIChat assembly; five `playground.*` services export context-v1 metadata and reject missing task identity/proactive calls. The AIChat contract DLL is removed. |
| Explicit registration and administrator overrides | AIChat `ExplicitRegistrationAndOverridesAsync`: empty registrations expose no tools, unselected services stay off, exact JSON arguments/results, name/description/schema/prompt/call limit overrides, disabled entries, name collisions, administrator and proactive scopes. |
| Provider identity and revocation | AIChat `ProviderChangesAndRevocationAsync`: another provider with the same service name receives zero calls; removal and unload are rejected after discovery. |
| Trusted context and legacy compatibility | AIChat `ContextAndLegacyAdaptersAsync`: model-supplied context remains business data; trusted sender/task identity and explicitly registered legacy follow-ups are preserved. |
| Dashboard registration, editing, persistence and removal | AIChat `DashboardRegistrationPersistenceAsync`: actual form handlers register/edit, save scope/schema/prompt/name overrides, reject duplicates and stale edits, remove registrations, and write only `tool_use.plugin_tools.entries`. |
| Attachment bytes and turn isolation | AIChat `RoundTripAndIsolationAsync`: input bytes, independent CSV snapshot, PNG/model attachment, WAV/audio callback, exact delivery order, invalid paths and foreign-turn handles rejected. |
| Actual Playground/Docker integration | AIChat `PlaygroundLiveChecks.RunAsync` / `PlaygroundLiveRoundTrip` on remote macOS: final SDK-only DLL loaded through `PluginBase.OnLoad`, input CSV processed by Docker, PNG/WAV returned through AIChat file IDs and send callbacks, Shell shares task files, reset retains original main environment. |
| Task expiry and storage eviction retain permanent content | Playground `ExpiryPreservesPermanent` and `EvictionAndPaths`: injected time/free space exercise 24-hour expiry, oldest-task eviction, active-task exclusion, path traversal and symlink rejection. |

## Quality review

Used `test-gap-analysis` and `assertion-quality`, with the .NET test-analysis extension. The repository uses executable verification programs and a throwing `Check` helper. Checks include exact collections and bytes, nested wire fields, state transitions, targeted persistence, negative permissions, and zero provider calls. None of the acceptance methods is assertion-free or relies solely on presence checks.

Review found an uncovered Dashboard edit path. Added a real edit-form invocation asserting all overrides/scopes and a second submission asserting stale-form rejection without another write. The focused suite then passed. This was a source-to-test reachability review; no empirical mutation score or coverage percentage is claimed.

The first real bridge test exposed `/var` symlink handling in its own temporary-directory setup. Normalized that fixture to `/private/var`; provider path validation was preserved. The corrected remote round trip passed.

## Completed commands

- `dotnet run --project Tests/Verification/Verification.csproj -c Release` (Playground): four acceptance groups passed.
- `dotnet run --project Tests/Verification/Verification.csproj -c Release -p:ShiroBotDevelopmentHostEnabled=false -- --plugin-tools-offline` (AIChat): five groups passed, including added edit/stale-form assertions.
- Published AIChat verification DLL with `--mcp-files-offline` and `--mcp-offline`: attachment, media, scope/size, naming, transports, permission and browser lease regression groups passed.
- Published final Playground DLL exercised remotely through AIChat verification `--playground-live`: passed.
- Full remote container acceptance completed with exit code 0: `ContainerLimits`, `FilesAndTemporaryPackages`, `FailedScriptPreservesDiagnostics`, `ShellFilesWorkdirAndDependencies`, `ShellTimeoutAndEgress`, and `PermanentEnvironmentAndTimeout` all passed. Durable evidence is under `/opt/shirobot/.deploy/playground-services-final-20261207/acceptance.log` and `acceptance.json`.

## Deployment

`deploy/upgrade_services.py` installed both final DLLs and confirmed all 949 permanent files retained their hashes, existing storage/resource/image configuration was preserved, the manual registration page discovers all five services, and registrations remain empty.

- Runtime: `ghcr.io/shirokaproject/playground-python@sha256:4737f5cfa10bb61b2b250e2346a75ab134e59543e8f897537ac7c9b4885e9cc3` (0.2.1, amd64/arm64 publication succeeded).
- Playground DLL SHA-256: `5ae590e4521120727092c24a703fbc487c78d409593e9f5cee33f201be6ff3e4`.
- AIChat DLL SHA-256: `5023dda2919c43b516c610d23536a29997c0ca982317dd6735d96b8082c7e4e8`.
- Old Python MCP is disabled, its container is stopped and LaunchAgent is outside LaunchAgents.
- Installed acceptance completed with exit code 0: `InstalledDashboardRun`, `InstalledDashboardShell`, `InstalledDashboardMaintenance`, `MigrationPreservesPermanent`, `InstalledPlugins`, and `PlaygroundLiveRoundTrip` all passed. Evidence is under `/opt/shirobot/.deploy/playground-services-final-20261207/installed-acceptance.log` and `installed-acceptance.json`.
- Final cleanup removed two precisely identified tasks from the interrupted test, verified that all 949 permanent files still matched, and confirmed no Playground containers remain running. The only permanent environment is the original `main`.

Actual platform message delivery is represented by send callbacks; no chat message was sent by these checks.
