# Contributing

Short version: branch from `develop`, keep the framework product-agnostic, add an offline test for
every framework behaviour change, regenerate what the contracts produce, open a pull request against
`develop`. The rules agents and humans share are in [`AGENTS.md`](AGENTS.md); this file adds what is
about *working together*.

## Where things live and who owns them

| Area | What changes there | Typical owner |
|------|--------------------|---------------|
| `framework/`, `tools/`, `scripts/ci/`, `.github/workflows/` | the reusable framework and tooling - every change is a library change | the framework / QA platform team |
| `services.catalog.json` (per product) | registering a service: name, key, URL, contract file, versions | the team that owns the service, reviewed by the platform team |
| `profiles/<customer>.json` | which services and versions a customer deployment has | whoever owns that deployment (delivery / DevOps) |
| `*.Clients/swagger/<service>.json` | the committed contract of a service | the service team |
| `*.Steps/<Service>/`, `*.Tests/<Service>/` | steps and tests of one service | the service team |
| `*.Tests/EndToEnd/`, `flows/` | business flows across services | QA / the teams of the services involved |

Encode this in [`.github/CODEOWNERS`](.github/CODEOWNERS) (a template is there) so the right people are
asked for review automatically. More on team topologies: [`docs/scaling.md`](docs/scaling.md).

## Workflow

1. Branch from `develop` (`feat/...`, `fix/...`); never push to `develop` or `main` directly.
2. Conventional commits: `feat:`, `fix:`, `test:`, `docs:`, `refactor:`, `ci:`, `chore:` with a scope
   where useful (`fix(core): ...`).
3. Before you push:

   ```bash
   dotnet build ApiTestFramework.sln                                   # 0 errors, no new warnings
   dotnet test framework/tests/ApiTestFramework.Framework.Tests        # offline
   python -m unittest discover -s tools/tests                          # when you touched tools/
   ./examples/demo-shop/api-tests/scripts/regenerate-all.sh --check    # generated files are up to date
   ```

   and the affected example fixtures against the stack (see `AGENTS.md`, Commands).
4. Pull request against `develop`: Summary - Changes - Validation (commands + results) - Risks /
   breaking changes. The `Tests` workflow must be green.

## Changing the framework

- Keep it product-agnostic: no service names, routes, ports or example types in `framework/`, `tools/`,
  `scripts/ci/`. A product-specific need becomes configuration or an extension point.
- Public API (`ApiTestFramework.Core`, `.Contracts`, `.OpenApi`, the `generator.json` /
  `openapi-tools.json` / catalog / profile schemas) is a contract for every consumer. Additive changes
  are fine; renames, removals and changed defaults go under **Changed** in [`CHANGELOG.md`](CHANGELOG.md)
  with a migration note.
- New setting: a default (code or `appsettings.test.json`) **and** a commented line in `.env.example`.
- New or upgraded dependency: ask first. Versions live in `framework/Directory.Packages.props`.
  FluentAssertions stays on 7.x (8.x is commercially licensed).

## Releasing

All packages share one version (`VersionPrefix` in `framework/Directory.Build.props`).

1. Move the `[Unreleased]` entries in `CHANGELOG.md` under the new version; bump `VersionPrefix`.
2. Merge to `develop` (and to `main` if you keep a release branch).
3. Tag the commit `vX.Y.Z` - the `Release` workflow builds, tests and packs; it publishes to the feed
   in the repository variable `NUGET_SOURCE` (secret `NUGET_API_KEY`) when that variable is set,
   otherwise the packages are attached to the workflow run.

Patch = fixes only. Minor = new features (before 1.0.0 it may break; say so in the changelog).
Major = breaking changes.

## Reporting problems

Bugs and ideas: an issue with the contract (or a reduced one) and the command that shows the problem.
Security: see [`SECURITY.md`](SECURITY.md) - do not open a public issue.
