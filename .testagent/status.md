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
- Full remote container acceptance is recorded by `deploy/verify_release_macos.py` in the deployment staging directory, with durable `acceptance.log` and `acceptance.json`.

Actual platform message delivery is represented by send callbacks; no chat message was sent by these checks.
