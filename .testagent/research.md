# Manual plugin service integration

Scope: Playground service exports and AIChat's plugin tool discovery, configuration, Dashboard and file bridge. The host already provides named JSON services, metadata and unload-safe calls; no host or SDK release is required.

Existing tests are executable .NET 11 verification programs with direct behavioral checks and DispatchProxy fixtures. AIChat contains pre-existing uncommitted work; preserve it and extend only the relevant integration paths.

Acceptance: Playground has no AIChat contract dependency; unregistered and newly discovered services are never model tools; registrations bind provider ID and full service name; metadata supplies schemas with optional administrator overrides; ordinary JSON, context/file envelopes and explicitly selected legacy chat tools work; disable/removal/unload/provider replacement are honored; model arguments cannot replace trusted context; image/audio/file transfer survives; settings persist without overwriting unrelated TOML; Dashboard supports selection, editing and removal.
