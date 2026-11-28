# Design-017: Aspire Publish & Deploy Workflow

**Status:** Accepted — Implemented (2026-04-25). AppHost parameter cleanup + CI `prepare-starwars`/`publish` wiring shipped (`3d2487b4b8`, `7c8df07f27`); `HolocronEnabled` compose forwarding added 2026-05-18 (`c9f596c959`).
**Date:** 2026-04-25
**Author:** Patrick Magee + Claude
**Related:** [ADR-005 MongoDB Migration Strategy](../../eng/adr/005-mongodb-migration-strategy.md), [Design-010 MongoDB Migration Environment Promotion](../010-mongodb-migration-environment-promotion/spec.md), [CLAUDE.md (Build & Run section)](../../CLAUDE.md)

## Problem

The Aspire AppHost orchestrates the four runtime apps (Frontend, Admin, ApiService, MongoDbMigrations) plus the MongoDB MCP sidecar. Going from a working `dotnet run --project src/StarWarsData.AppHost` to a deployable Docker Compose bundle (`docker-compose.yaml` + filled-in `.env`) was unclear: parameter values lived in a mix of OS environment variables (`STARWARS_OPENAI_KEY`, `KEYCLOAK_ADMIN_SECRET`) and `dotnet user-secrets` (mongo creds), which forced the operator to remember which secret lived where, and to set the env vars in their shell before any publish/deploy command would resolve them.

Compounding that, the three Aspire CLI commands in this space — `aspire publish`, `aspire do prepare-<env>`, and `aspire deploy` — *look* similar but produce very different artifacts, and only one of them actually fills the `.env` from local secrets.

## Aspire publish lifecycle

Three commands operate on the Docker Compose environment resource (`AddDockerComposeEnvironment("starwars")` in [src/StarWarsData.AppHost/Program.cs](../../src/StarWarsData.AppHost/Program.cs)):

| Command | Output | Parameter resolution | Builds images? | Deploys? |
| --- | --- | --- | --- | --- |
| `aspire publish` | `docker-compose.yaml` + **unfilled** `.env` template | None — placeholders only | No | No |
| `aspire do prepare-starwars -e <env>` | `docker-compose.yaml` + **filled** `.env.<env>` + container images | Full chain (env vars → user-secrets → appsettings → prompt) | Yes | No |
| `aspire deploy -e <env>` | Same as `prepare`, then `docker compose up` | Full chain | Yes | Yes |

`publish` is the "hand the artifact to CI" path — secrets get injected later by the pipeline. `prepare` is the "I want a fully-baked bundle locally" path. `deploy` is `prepare` plus `docker compose up`.

All three respect the `-e | --environment <name>` flag, which sets `DOTNET_ENVIRONMENT` for the AppHost run, drives `appsettings.{Environment}.json` selection, and names the output env file (`.env.Production`, `.env.Staging`, etc.).

## Parameter resolution order

For any `builder.AddParameter("name")` call, Aspire resolves the value at publish/prepare/deploy time in this order:

1. **`AddParameter("name", value: "...")` inline** — if `value:` is supplied, it **wins** over everything else. It is treated as the *resolved* value, not a fallback. Don't use `value:` if you want config sources to drive the parameter.
2. **Environment variable** `Parameters__<name>` (double underscore separator, dashes in the parameter name become single underscores: `mongo-password` → `Parameters__mongo_password`).
3. **AppHost configuration** — `appsettings.json`, `appsettings.{Environment}.json`, **user-secrets** (the AppHost project's own user-secrets store, *but see caveat below*), or any other `IConfiguration` source under the `Parameters:<name>` key.
4. **Interactive prompt** — Aspire dashboard at run time, or CLI prompt at publish/prepare/deploy time. Fails with a hard error in `--non-interactive` mode.

**Empty string is not "having a value."** A user-secret or env var of `""` does *not* satisfy `AddParameter("name", secret: true)` — Aspire treats it as missing and the prepare step fails with `Parameter resource could not be used because configuration key 'Parameters:<name>' is missing and the Parameter has no default value`. Since **Aspire 17** this also applies to an inline `value: ""` on a *required* parameter ([Required parameters reject empty values](https://aspire.dev/whats-new/aspire-17/#required-parameters-reject-empty-values)). If the parameter genuinely may be empty or absent, mark it `.AsOptional()`: an explicitly configured empty optional value stays `""`, an unset optional value resolves to `null` (env var omitted) and is never prompted for. Don't make required credentials optional just to dodge the check.

**User-secrets are loaded only in `Development` by default.** Standard .NET behavior: `AddUserSecrets()` registers itself only when `DOTNET_ENVIRONMENT=Development`. The AppHost's [Program.cs](../../src/StarWarsData.AppHost/Program.cs) explicitly calls `builder.Configuration.AddUserSecrets(typeof(Program).Assembly, optional: true)` so secrets resolve in *all* environments — including `aspire do prepare-starwars -e Production` runs from a developer machine. Without this line, local Production prepares fail unless every secret is supplied via `Parameters__*` env vars.

**Deployment state cache.** Aspire writes resolved parameter values to `~/.aspire/deployments/<hash>/<environment>.json` after every successful prepare/publish/deploy. **The cache is read on subsequent runs and overrides current config sources** — meaning if you change a parameter's source (move it from `value:` to user-secrets, or change an `appsettings.Production.json` value), the cached value sticks until you delete the file. When debugging "why is this still resolving to the old value," check `~/.aspire/deployments/` first.

## Decisions

### Use user-secrets for *all* parameter values, not OS env vars

The AppHost project's user-secrets store (`dotnet user-secrets set "Parameters:<name>" <value> --project src/StarWarsData.AppHost`) owns every secret needed at publish/prepare/deploy time:

- `Parameters:openapi` — OpenAI API key (was previously read from `STARWARS_OPENAI_KEY` env var)
- `Parameters:mongo-user`, `Parameters:mongo-password`, `Parameters:mongo-host`, `Parameters:mongo-port`

`STARWARS_OPENAI_KEY` is still consumed at runtime by the API service for the live agent loop, but the AppHost no longer reads it. This means `aspire do prepare-starwars -e Production` works with no env-var dance — the operator only has to manage one secret store.

### `keycloak-admin-secret` keeps an inline empty default

`AddParameter("keycloak-admin-secret", value: "", secret: true).AsOptional()` (`.AsOptional()` added for Aspire 17, which otherwise rejects the empty inline value) — the parameter exists in the model so the AppHost dependency wiring stays valid, but the *real* value is injected into the running container at `docker compose up` time via the host's `KEYCLOAK_ADMIN_SECRET` env var. This is wired through `ConfigureComposeFile` which writes `Settings__KeycloakAdminClientSecret = "${KEYCLOAK_ADMIN_SECRET:-}"` directly into the apiservice service definition.

This split keeps the secret out of the deployable artifact (`.env.Production`) entirely — only the deploy host ever sees it.

### `openai-admin-key` is optional

`AddParameter("openai-admin-key", secret: true).AsOptional()` — the Admin billing sync no-ops when the key is empty or absent, so dev machines without an org admin key are neither prompted nor blocked. The published `.env.Production` template still carries the `OPENAI_ADMIN_KEY=` placeholder (verified against Aspire 17.0 `aspire publish` output), so prod fills it as before.

### Output: `aspire-output/` is gitignored, treated as ephemeral

Both `.env` (template) and `.env.<env>` (filled, contains real secrets) live in `src/StarWarsData.AppHost/aspire-output/`, covered by the `aspire-output/` rule in [.gitignore](../../.gitignore). Regenerate freely; never commit; never edit by hand.

## Operator workflow

```bash
# One-time setup — populate the AppHost user-secrets store
dotnet user-secrets set "Parameters:openapi"        "sk-proj-..."  --project src/StarWarsData.AppHost
dotnet user-secrets set "Parameters:mongo-user"     "admin"        --project src/StarWarsData.AppHost
dotnet user-secrets set "Parameters:mongo-password" "..."          --project src/StarWarsData.AppHost
dotnet user-secrets set "Parameters:mongo-host"     "192.168.1.x"  --project src/StarWarsData.AppHost
dotnet user-secrets set "Parameters:mongo-port"     "27018"        --project src/StarWarsData.AppHost

# Build images + write a filled .env.Production for the prod deploy host
aspire do prepare-starwars -e Production \
  --apphost src/StarWarsData.AppHost/StarWarsData.AppHost.csproj \
  --non-interactive

# Inspect the artifact
ls src/StarWarsData.AppHost/aspire-output/
# → docker-compose.yaml, .env (template), .env.Production (filled)
```

On the deploy host, set `KEYCLOAK_ADMIN_SECRET` in the shell, then `docker compose --env-file .env.Production up -d`.

## Aspire CLI version notes

This workflow was designed on **Aspire 13.2** (2026-04-25) and re-verified on **Aspire 17.0** (2026-11-28): `aspire publish` (`--apphost`, `-e`, `--non-interactive`, `--output-path`), `aspire do push` and `aspire do prepare-starwars` keep the same flags and step graph, and the published `docker-compose.yaml` / `.env` keys are unchanged apart from the dashboard image moving to `mcr.microsoft.com/aspire/nightly/dashboard:17.0` with `ASPIRE_DASHBOARD_TELEMETRY_OPTOUT=true` ([Aspire 17 what's new](https://aspire.dev/whats-new/aspire-17/)). Behavior may shift in future versions — always check `aspire <command> --help` before relying on a flag, and use `mcp__aspire__search_docs` / `get_doc` to verify against current Aspire docs.

Aspire 17 specifics:

- **The Aspire CLI is the only publish entry point.** C# AppHosts require the CLI bundle ([ASPIRE013](https://aspire.dev/diagnostics/aspire013/)) and `dotnet run` hands the AppHost to `aspire run`, so `dotnet run --project src/StarWarsData.AppHost -- --operation publish` fails in publish mode — use `aspire publish` / `aspire do …` ([Aspire SDK: running with dotnet run](https://aspire.dev/get-started/aspire-sdk/#running-with-dotnet-run)).
- **The AppHost is a plain `Microsoft.NET.Sdk` project** with `Aspire.Hosting.AppHost` + `Aspire.Hosting.Docker`; `Aspire.AppHost.Sdk` is obsolete ([ASPIRE012](https://aspire.dev/diagnostics/aspire012/)). Projects are still registered with the legacy `AddProject<Projects.X>` model (watch support), see the comment on `AddLegacyProject` in [Program.cs](../../src/StarWarsData.AppHost/Program.cs).

## CI publishing pipeline

[.github/workflows/deploy.yml](../../.github/workflows/deploy.yml) (the `Build & Publish` workflow) runs on every push to `main`:

1. Builds the solution + runs the unit-test tier.
2. `aspire do push` — builds and pushes container images to `ghcr.io/pjmagee/starwars-data` (versioned via GitVersion semVer + a `latest` tag).
3. `aspire publish -e Production` — emits `docker-compose.yaml` + an **unfilled** `.env.Production` template into `./aspire-output/`. The published artifact contains placeholders only; the deploy host materializes real values from its own secret store. A grep guard runs after publish and fails the build if the artifact ever contains text matching a live credential pattern, as a forward-compatibility check against changes in Aspire's `publish` contract.
4. Uploads the `release` artifact (compose + template) and pushes a `vX.Y.Z` git tag.

The deploy host runs `docker compose --env-file .env.Production up -d` after filling the template. CI must use `aspire publish` (not `prepare-starwars` or `deploy`) for any step that produces an uploaded artifact, so the artifact stays free of resolved parameter values.

## Out of scope / not done

- **`aspire deploy` end-to-end.** Tested only through `prepare-starwars` locally. The full `deploy` path that calls `docker compose up` against the deploy host hasn't been exercised from this machine.
- **Per-environment user-secrets.** All operators today share one user-secrets store on the dev machine. If multiple environments need different secrets locally, the right pattern is per-environment `appsettings.{Environment}.json` files in the AppHost project (which Aspire respects via `-e <env>`), not multiple user-secret stores.
