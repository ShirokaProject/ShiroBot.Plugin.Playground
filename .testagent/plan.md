# Implementation and verification

1. Export a neutral `playground.*` contract with `context-v1` metadata and preserve sandbox authorization and attachment snapshots. Verify exports and request/result serialization in Playground's verification executable.
2. Replace automatic AIChat discovery with explicit registration entries, provider checks and ordinary JSON/context/legacy adapters. Verify empty selection, newly added interfaces, overrides, disabled entries, collisions, missing/replaced providers and trusted context.
3. Add the plugin tool management Dashboard and persistent configuration edits. Verify registration/removal and preservation of unrelated settings.
4. Extend the existing file round-trip tests for the new service envelope and rerun legacy attachment, MCP and sandbox checks. Review final assertions and record successful commands in status.md.
